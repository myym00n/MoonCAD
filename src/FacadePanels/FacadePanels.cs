using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.AutoCAD.Windows;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using Transparency = Autodesk.AutoCAD.Colors.Transparency;
using Font = System.Drawing.Font;

[assembly: CommandClass(typeof(FacadePanels.Commands))]
[assembly: System.Reflection.AssemblyVersion("1.2.18.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.2.18.0")]
#if !NETFRAMEWORK && !NET8_0_OR_GREATER
[assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v8.0")]
#endif

namespace FacadePanels
{
    public partial class Commands
    {
        private static bool IsFiniteNumber(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private const string FrontLayer = "FP-Фасад";
        private const string TopLayer = "FP-Сверху";
        private const string SideLayer = "FP-Сбоку";
        private const string LeftLayer = "FP-Слева";
        private const string DatumLayer = "FP-Отметка";
        private const string GuidesLayer = "FP-Проецирование";
        private const string DatumKey = "FACADE_PANELS_COMMON_DATUM";
        private const string SourceKey = "FACADE_PANELS_SOURCE";
        private const string CloudDxfName = "ACDBPOINTCLOUDEX";
        private const string EnglishKeywordSuffix = "English";
        private static PaletteSet palette;
        private static Label sectionStatus;
        private static CheckedListBox savedSectionList;
        private static CheckedListBox savedFragmentList;
        private static bool refreshingWorkingLists;

        private static void AddRussianKeyword(KeywordCollection keywords, string name, string russian)
        {
            string primary = Ui.Text(russian, name);
            string alternate = Ui.Text(name, russian);
            keywords.Add(name, primary, primary);
            keywords.Add(name + EnglishKeywordSuffix, alternate, alternate, false, true);
        }

        private static string KeywordName(PromptResult result, string defaultName = "")
        {
            if (string.IsNullOrEmpty(result.StringResult)) return defaultName;
            string value = result.StringResult;
            return value.EndsWith(EnglishKeywordSuffix, StringComparison.Ordinal)
                ? value.Substring(0, value.Length - EnglishKeywordSuffix.Length) : value;
        }

        private static void RefreshSectionList(Database db, bool preferActive = true)
        {
            string key = (preferActive ? ActiveSavedCut(db) : null) ?? (savedSectionList.SelectedItem as SavedCut)?.Key;
            refreshingWorkingLists = true;
            savedSectionList.BeginUpdate();
            savedFragmentList.BeginUpdate();
            try
            {
                savedSectionList.Items.Clear();
                savedFragmentList.Items.Clear();
                using var tr = db.TransactionManager.StartOpenCloseTransaction();
                var root = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                var views = ReadWorkingViews(tr, root);
                foreach (var cut in ReadCuts(db))
                {
                    bool visible = views.Exists(view => view.Key == cut.Key && IsUnfoldVisible(tr, view.Preview));
                    int index = savedSectionList.Items.Add(cut, visible);
                    if (cut.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) savedSectionList.SelectedIndex = index;
                }
                foreach (var view in views.Where(item => item.IsFragment).OrderBy(item => item.Key))
                    savedFragmentList.Items.Add(view, IsUnfoldVisible(tr, view.Preview));
            }
            finally
            {
                savedSectionList.EndUpdate();
                savedFragmentList.EndUpdate();
                refreshingWorkingLists = false;
            }
        }

        private static void UpdateSectionListAfterCommand(object sender, CommandEventArgs args)
        {
            if (sender is not Document doc || doc != Acad.DocumentManager.MdiActiveDocument || !palette.Visible) return;
            switch (args.GlobalCommandName)
            {
                case "FPCUT": case "FPFOCUS": case "FPRESTORE": case "FPFRAGMENTVIS": case "FPONEVIEW":
                    RefreshFocusIndicator(doc.Database);
                    RefreshSectionList(doc.Database, false);
                    break;
                case "FPSLICE": case "FPSECTION": case "FPSECTIONLINE": case "FPSECTIONAREA":
                case "UNDO": case "U": case "REDO": case "MREDO": case "OOPS":
                    RefreshFocusIndicator(doc.Database);
                    RefreshSectionList(doc.Database);
                    RefreshUnfoldList(doc.Database);
                    break;
                case "FPUNFOLDSHOW": case "FPUNFOLDVIEW": case "FPUNFOLDEND":
                case "FPUNFOLDZONE": case "FPUNFOLDADDZONE": case "FPUNFOLDGAP":
                case "FPUNFOLDREFRESHZONES": case "FPUNFOLDDELETE": case "FPUNFOLDREPAIR":
                    RefreshFocusIndicator(doc.Database);
                    RefreshUnfoldList(doc.Database);
                    break;
            }
        }

        [CommandMethod("FPPANEL")]
        public void ShowPalette() => ShowToolPalette(false);

        [CommandMethod("FPSECPANEL")]
        public void ShowSectionPalette() => ShowToolPalette(true);

        [CommandMethod("FPUNFOLDPANEL")]
        public void ShowBuildingUnfoldPalette() => ShowUnfoldPalette();

        private static void ShowUnfoldPalette()
        {
            ShowToolPalette(false);
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (doc != null) RemoveOldUnfoldMasks(doc.Database);
            palette?.Activate(3);
        }

        [CommandMethod("FPPALTOGGLE")]
        public void ToggleToolPalette()
        {
            if (palette?.Visible == true) palette.Visible = false;
            else ShowToolPalette(false);
        }

        private static void ShowToolPalette(bool openSections)
        {
            var document = Acad.DocumentManager.MdiActiveDocument;
            if (document == null) return;
            bool firstShow = palette == null;
            if (palette == null)
            {
                // A restore command would let AutoCAD invoke FPPANEL while restoring its startup workspace.
                palette = new PaletteSet("MoonCAD", new Guid("dea4e5cf-0e22-4397-bee9-b74a922882ca"))
                {
                    Style = PaletteSetStyles.ShowAutoHideButton | PaletteSetStyles.ShowCloseButton,
                    DockEnabled = DockSides.Left | DockSides.Right,
                    DeviceIndependentMinimumSize = new Size(300, 300)
                };
                palette.Add(Ui.Text("Сечения", "Sections"), SectionPage());
                palette.Add(Ui.Text("Привязка", "Alignment"), ReferencePage());
                palette.Add(Ui.Text("Отображение", "Display"), DisplayPage());
                palette.Add(Ui.Text("Развёртка", "Unfold"), UnfoldPage());
                unfoldMap = new UnfoldMap { Dock = DockStyle.Fill };
                palette.Add(Ui.Text("Схема", "Map"), unfoldMap);
                palette.Add(Ui.Text("О проекте", "About"), MoonCadProjectPage());
                Acad.DocumentManager.DocumentActivated += (_, e) =>
                {
                    if (e.Document == null) return;
                    e.Document.CommandEnded -= UpdateSectionListAfterCommand;
                    e.Document.CommandEnded += UpdateSectionListAfterCommand;
                    if (palette.Visible)
                    {
                        RefreshFocusIndicator(e.Document.Database);
                        savedSectionList.SelectedIndex = -1;
                        RefreshSectionList(e.Document.Database);
                        unfoldList.SelectedIndex = -1;
                        RefreshUnfoldList(e.Document.Database);
                    }
                };
            }
            document.CommandEnded -= UpdateSectionListAfterCommand;
            document.CommandEnded += UpdateSectionListAfterCommand;
            using (var tr = document.Database.TransactionManager.StartTransaction())
            {
                var root = (DBDictionary)tr.GetObject(document.Database.NamedObjectsDictionaryId, OpenMode.ForWrite);
                MigrateWorkingViews(tr, root);
                tr.Commit();
            }
            RefreshFocusIndicator(document.Database);
            RefreshSectionList(document.Database);
            RefreshUnfoldList(document.Database);
            palette.Visible = true;
            if (firstShow) palette.DeviceIndependentSize = new System.Windows.Size(390, 720);
            if (openSections) palette.Activate(0);
        }

        private static Control DisplayPage()
        {
            var page = new PalettePage();
            int pointSize = Convert.ToInt32(Acad.GetSystemVariable("POINTCLOUDPOINTSIZE"));
            int detail = Convert.ToInt32(Acad.GetSystemVariable("POINTCLOUDLOD"));
            page.NumericAction(Ui.Text("Размер точек", "Point size"), Ui.Text("пкс", "px"), 1, 10, Math.Max(1, Math.Min(10, pointSize)), "FPPOSIZE", "•",
                Ui.Text("Меняет размер каждой видимой точки на экране в пикселях. Увеличь значение, если точки на экране слишком мелкие.", "Change the on-screen point size in pixels. Increase it if the points look too small."));
            page.NumericAction(Ui.Text("Детализация", "Level of detail"), "", 1, 10, Math.Max(1, Math.Min(10, detail)), "FPLOD", "⠿",
                Ui.Text("Меняет объём точек, отображаемых AutoCAD. На большом облаке снизь значение, если вид тормозит при приближении.", "Change how many points AutoCAD displays. Reduce it if zooming through a large cloud is slow."));
            page.NumericAction(Ui.Text("Прозрачность", "Transparency"), "%", 0, 90, 30, "FPALPHA", "◩",
                Ui.Text("Делает выбранное облако полупрозрачным, чтобы линии и размеры легче читались. Ноль возвращает непрозрачный вид.", "Make the selected cloud translucent so lines and dimensions are easier to read. Set 0 for full opacity."));
            page.Action(Ui.Text("Показать / скрыть проекции", "Show / hide projections"), "FPVIEWS", "◉",
                Ui.Text("Переключает слои разложенных копий облака. Исходная ссылка и обведённые линии остаются доступными.", "Toggle the layers of projected cloud copies. The source reference and traced lines stay available."));
            page.Action(Ui.Text("Временно показать всё облако", "Temporarily show the entire cloud"), "FPCROPTOGGLE", "⊡",
                Ui.Text("Переключает отображение подрезки выбранного облака. Повторный запуск возвращает подрезанный вид.", "Toggle cropping on the selected cloud. Run it again to restore the cropped view."));
            page.Action(Ui.Text("Состояния подрезки", "Crop states"), "_.POINTCLOUDCROPSTATE", "▣",
                Ui.Text("Сохраняет и восстанавливает именованные состояния подрезки AutoCAD.", "Save and restore named AutoCAD crop states."));
            page.Action(Ui.Text("Палитра цветов и диапазон", "Color map and range"), "_.POINTCLOUDCOLORMAP", "▤",
                Ui.Text("Открывает настройку цветовой карты и диапазонов интенсивности или высоты.", "Set the color map and the intensity or elevation range."));
            page.Action(Ui.Text("Диспетчер облаков", "Point Cloud Manager"), "_.POINTCLOUDMANAGER", "☷",
                Ui.Text("Открывает штатное управление видимостью сканов и регионов структурированного облака.", "Open AutoCAD's visibility controls for scans and regions in structured point clouds."));
            return page;
        }

        private static Control ReferencePage()
        {
            var page = new PalettePage();
            page.Action(Ui.Text("Общая отметка по линии", "Shared datum line"), "FPDATUM", "━",
                Ui.Text("Начерти горизонтальный отрезок двумя кликами или выбери готовый. Первый клик задаёт высоту, второй — длину. При смене отметки красные линии сдвигаются вместе.", "Draw a horizontal line with two clicks or select an existing line. The first click sets the elevation and the second sets the length. Changing the datum moves the red lines together."));
            page.Action(Ui.Text("Перенос ширины с вида сверху", "Transfer width from top view"), "FPGUIDE Vertical", "↕",
                Ui.Text("Проводит вертикальную направляющую по выбранной точке вида сверху. Направляющая проходит через ту же координату X на фасаде.", "Draw a vertical guide through the selected top-view point, at the same X coordinate on the façade."));
            page.Action(Ui.Text("Перенос высоты с вида сбоку", "Transfer height from side view"), "FPGUIDE Horizontal", "↔",
                Ui.Text("Проводит горизонтальную направляющую по выбранной точке бокового вида. На фасаде она проходит на той же высоте.", "Draw a horizontal guide through the selected side-view point, at the same elevation on the façade."));
            page.Action(Ui.Text("Координата контрольной точки", "Control-point coordinates"), "_.ID", "⊙",
                Ui.Text("Показывает координаты выбранной точки в командной строке.", "Show the coordinates of the selected point on the command line."));
            page.Action(Ui.Text("Сохранить вид вместе с ПСК", "Save view with UCS"), "FPSAVEVIEW", "▣",
                Ui.Text("Сохраняет именованный вид с направлением камеры и текущей ПСК.", "Save a named view with the current camera direction and UCS."));
            page.Action(Ui.Text("Восстановить именованный вид", "Restore named view"), "_.-VIEW _Restore", "↶",
                Ui.Text("Восстанавливает сохранённый вид по имени, введённому в командной строке.", "Restore a saved view by entering its name on the command line."));
            return page;
        }

        private static void SetFocusIndicator(bool active)
        {
            if (sectionStatus != null) sectionStatus.Text = active ? Ui.Text("Рабочий вид открыт", "Working view open") : Ui.Text("Полный вид", "Full view");
        }

        private static void RefreshFocusIndicator(Database db)
        {
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                SetFocusIndicator(dict.Contains(FocusKey) ||
                    ReadWorkingViews(tr, dict).Exists(view => IsUnfoldVisible(tr, view.Preview)));
            }
        }

        private static Control SectionPage()
        {
            var page = new PalettePage();
            sectionStatus = page.AddReadout(Ui.Text("Полный вид", "Full view"));
            savedSectionList = new CheckedListBox
            {
                Height = 165,
                CheckOnClick = true,
                IntegralHeight = false,
                AccessibleName = Ui.Text("Сечения этого чертежа", "Sections in this drawing"),
                BackColor = Color.FromArgb(42, 52, 60),
                ForeColor = Color.WhiteSmoke
            };
            savedSectionList.ItemCheck += (_, e) =>
            {
                if (!refreshingWorkingLists && savedSectionList.Items[e.Index] is SavedCut cut)
                    PalettePage.Run($"FPCUT {(e.NewValue == CheckState.Checked ? "Show" : "Hide")} {cut.Key}");
            };
            page.AddList(savedSectionList, Ui.Text("Отметь галочками сечения, которые нужно показывать одновременно.", "Check all sections you want to show together."));
            page.AddReadout(Ui.Text("Обрезанные фрагменты", "Cropped fragments"));
            savedFragmentList = new CheckedListBox
            {
                Height = 115, CheckOnClick = true, IntegralHeight = false,
                BackColor = Color.FromArgb(42, 52, 60), ForeColor = Color.WhiteSmoke
            };
            savedFragmentList.ItemCheck += (_, e) =>
            {
                if (!refreshingWorkingLists && savedFragmentList.Items[e.Index] is WorkingView view)
                    PalettePage.Run($"FPFRAGMENTVIS {view.Key} {(e.NewValue == CheckState.Checked ? 1 : 0)}");
            };
            page.AddList(savedFragmentList, Ui.Text("Покажи или скрой рабочий фрагмент. Переключение окон его сохраняет.", "Show or hide a working fragment. Switching viewports keeps the fragment."));
            page.Action(Ui.Text("Привязать к фасаду", "Align to façade"), "FPCUT Anchor", "⊕",
                Ui.Text("Выбери основной фасад. Горизонтальное сечение сохранит X, вертикальное — высоту Y.", "Select the main façade. Horizontal sections keep X and vertical sections keep elevation Y."),
                () => RunSelected("Anchor"));
            var position = page.SectionInput(Ui.Text("Центр", "Center"), Ui.Text("Положение центра сечения в единицах DWG.", "Center position of the section in drawing units."), (Ui.Text("Задать", "Set"), value => EditSelectedCut("Center", value)));
            var step = page.SectionInput(Ui.Text("Шаг", "Step"), Ui.Text("Сдвиг центра на указанный шаг в единицах DWG.", "Move the center by this step in drawing units."),
                ("↓", value => EditSelectedCut("Move", value, -1)),
                ("↑", value => EditSelectedCut("Move", value)));
            var thickness = page.SectionInput(Ui.Text("Толщина", "Thickness"), Ui.Text("Полная толщина сечения в единицах DWG. Границы меняются поровну вокруг центра.", "Full section thickness in drawing units. Both boundaries move equally around the center."),
                (Ui.Text("Задать", "Set"), value => EditSelectedCut("Thickness", value)));
            string stepForSection = null;
            void EditSelectedCut(string action, string input, int sign = 1)
            {
                if (savedSectionList.SelectedItem is not SavedCut cut) return;
                if (!TrySectionNumber(input, out double value) || (action != "Center" && value <= 0))
                {
                    var editor = Acad.DocumentManager.MdiActiveDocument?.Editor;
                    editor?.WriteMessage(action == "Center" ? Ui.Text("\nУкажи число для положения центра.", "\nEnter a number for the center position.")
                        : Ui.Text("\nШаг и толщина должны быть положительными числами.", "\nStep and thickness must be positive numbers."));
                    return;
                }
                PalettePage.Run($"FPCUT {action} {cut.Key} {(sign * value).ToString("R", CultureInfo.InvariantCulture)}");
            }
            position.Row.Enabled = step.Row.Enabled = thickness.Row.Enabled = false;
            savedSectionList.SelectedIndexChanged += (_, __) =>
            {
                if (savedSectionList.SelectedItem is not SavedCut cut)
                {
                    position.Row.Enabled = step.Row.Enabled = thickness.Row.Enabled = false;
                    position.Field.Clear();
                    thickness.Field.Clear();
                    return;
                }
                position.Caption.Text = cut.IsLine ? Ui.Text("От линии", "From line") : cut.Side == CutSide.Level
                    ? Ui.Text("Z (МСК)", "Z (WCS)") : cut.IsPlan ? Ui.Text("Y фасада", "Façade Y") : Ui.Text("X фасада", "Façade X");
                position.Field.Text = cut.Center.ToString("G15", CultureInfo.CurrentCulture);
                thickness.Field.Text = cut.Thickness.ToString("G15", CultureInfo.CurrentCulture);
                step.Buttons[0].Text = cut.Side == CutSide.Level || cut.IsPlan ? "↓" : "←";
                step.Buttons[1].Text = cut.Side == CutSide.Level || cut.IsPlan ? "↑" : "→";
                if (!string.Equals(stepForSection, cut.Key, StringComparison.OrdinalIgnoreCase))
                {
                    step.Field.Text = cut.Thickness.ToString("G15", CultureInfo.CurrentCulture);
                    stepForSection = cut.Key;
                }
                position.Row.Enabled = step.Row.Enabled = thickness.Row.Enabled = true;
            };
            void RunSelected(string action)
            {
                if (savedSectionList.SelectedItem is SavedCut cut)
                    PalettePage.Run($"FPCUT {action} {cut.Key}");
            }
            page.Action(Ui.Text("Открыть выбранное", "Open selected"), "FPCUT Open", "▶",
                Ui.Text("Приблизь выбранное сечение и его фасад.", "Zoom to the selected section and its façade."), () => RunSelected("Open"));
            page.Action(Ui.Text("Переименовать выбранное", "Rename selected"), "FPCUT Rename", "✎",
                Ui.Text("Запрашивает новое имя выбранного сечения. Имя сохраняется вместе с чертежом.", "Enter a new name for the selected section. The name is saved in the drawing."), () => RunSelected("Rename"));
            page.Action(Ui.Text("Удалить выбранное сечение", "Delete selected section"), "FPCUT Delete", "×",
                Ui.Text("Удали определение сечения и его рабочее представление.", "Delete the section definition and its working view."), () => RunSelected("Delete"));
            return page;
        }

        [CommandMethod("FPTOP")]
        public void Top()
        {
            var document = Acad.DocumentManager.MdiActiveDocument;
            if (!InModel(document.Editor)) return;
            document.Editor.Command("_.PLAN", "_World");
        }

        [CommandMethod("FPALIGN")]
        public void AlignFacade()
        {
            var document = Acad.DocumentManager.MdiActiveDocument;
            var editor = document.Editor;
            if (!InModel(editor)) return;
            Matrix3d? frame = PickFacadeFrame(editor);
            if (!frame.HasValue) return;
            editor.CurrentUserCoordinateSystem = frame.Value;
            editor.Command("_.PLAN", "_Current");
            editor.WriteMessage(Ui.Text("\nПСК фасада готова. X вдоль стены, Y по высоте.", "\nFaçade UCS ready. X runs along the wall and Y is elevation."));
        }

        private static Matrix3d? PickFacadeFrame(Editor editor)
        {
            Matrix3d oldUcs = editor.CurrentUserCoordinateSystem;
            int oldSnapZ = Convert.ToInt32(Acad.GetSystemVariable("OSNAPZ"));
            try
            {
                editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
                Acad.SetSystemVariable("OSNAPZ", 0);
                PromptPointResult start = editor.GetPoint(Ui.Text("\nНачало стены слева на виде фасада: ", "\nStart of wall on the left in the façade view: "));
                if (start.Status != PromptStatus.OK) return null;

                var options = new PromptPointOptions(Ui.Text("\nВторая точка вдоль стены вправо на виде фасада: ", "\nSecond point to the right along the wall in the façade view: "))
                {
                    BasePoint = start.Value,
                    UseBasePoint = true
                };
                PromptPointResult end = editor.GetPoint(options);
                if (end.Status != PromptStatus.OK) return null;

                Vector3d horizontal = new Vector3d(end.Value.X - start.Value.X,
                    end.Value.Y - start.Value.Y, 0);
                if (horizontal.Length < 1e-8)
                {
                    editor.WriteMessage(Ui.Text("\nВыбери две разные точки вдоль стены на виде сверху.", "\nPick two distinct points along the wall in plan."));
                    return null;
                }
                Vector3d x = horizontal.GetNormal();
                Vector3d y = Vector3d.ZAxis;
                return Matrix3d.AlignCoordinateSystem(Point3d.Origin, Vector3d.XAxis, Vector3d.YAxis,
                    Vector3d.ZAxis, start.Value, x, y, x.CrossProduct(y));
            }
            finally
            {
                Acad.SetSystemVariable("OSNAPZ", oldSnapZ);
                editor.CurrentUserCoordinateSystem = oldUcs;
            }
        }

        [CommandMethod("FPFLIP")]
        public void FlipFacade()
        {
            var editor = Acad.DocumentManager.MdiActiveDocument.Editor;
            if (!InModel(editor)) return;
            var frame = editor.CurrentUserCoordinateSystem.CoordinateSystem3d;
            if (Math.Abs(frame.Yaxis.DotProduct(Vector3d.ZAxis) - 1) > 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nСначала задай ПСК фасада по двум точкам.", "\nSet the façade UCS using two points first."));
                return;
            }
            editor.CurrentUserCoordinateSystem = Matrix3d.AlignCoordinateSystem(Point3d.Origin,
                Vector3d.XAxis, Vector3d.YAxis, Vector3d.ZAxis,
                frame.Origin, frame.Xaxis.Negate(), frame.Yaxis, frame.Zaxis.Negate());
            editor.Command("_.PLAN", "_Current");
        }

        [CommandMethod("FPALIGNEDTOP")]
        public void AlignedTop()
        {
            var editor = Acad.DocumentManager.MdiActiveDocument.Editor;
            if (!InModel(editor)) return;
            Matrix3d ucs = editor.CurrentUserCoordinateSystem;
            var frame = ucs.CoordinateSystem3d;
            if (Math.Abs(frame.Yaxis.DotProduct(Vector3d.ZAxis) - 1) > 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nСначала задай вертикальную ПСК фасада.", "\nSet a vertical façade UCS first."));
                return;
            }
            object follow = Acad.GetSystemVariable("UCSFOLLOW");
            try
            {
                Acad.SetSystemVariable("UCSFOLLOW", 0);
                editor.CurrentUserCoordinateSystem = HorizontalFrame(frame);
                editor.Command("_.PLAN", "_Current");
            }
            finally
            {
                editor.CurrentUserCoordinateSystem = ucs;
                Acad.SetSystemVariable("UCSFOLLOW", follow);
            }
        }

        private static Matrix3d HorizontalFrame(CoordinateSystem3d frame) => Projection(frame.Origin,
            frame.Xaxis, Vector3d.ZAxis.CrossProduct(frame.Xaxis), Vector3d.ZAxis);

        [CommandMethod("FPSAVEVIEW")]
        public void SaveView()
        {
            var editor = Acad.DocumentManager.MdiActiveDocument.Editor;
            if (!InModel(editor)) return;
            var options = new PromptStringOptions(Ui.Text("\nИмя вида, например North: ", "\nView name, for example North: ")) { AllowSpaces = true };
            var result = editor.GetString(options);
            if (result.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(result.StringResult)) return;
            object original = Acad.GetSystemVariable("UCSVIEW");
            try
            {
                Acad.SetSystemVariable("UCSVIEW", 1);
                string name = result.StringResult.Trim();
                var db = Acad.DocumentManager.MdiActiveDocument.Database;
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    if (((ViewTable)tr.GetObject(db.ViewTableId, OpenMode.ForRead)).Has(name))
                    {
                        editor.WriteMessage(Ui.Text("\nТакой вид уже существует. Выбери другое имя.", "\nThis view already exists. Choose a different name."));
                        return;
                    }
                }
                editor.Command("_.-VIEW", "_Save", name);
            }
            finally { Acad.SetSystemVariable("UCSVIEW", original); }
        }

        [CommandMethod("FPLAYOUT", CommandFlags.UsePickSet)]
        public void CropAndProject()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            ObjectId sourceId = FindLayoutSource(doc);
            if (sourceId.IsNull) return;

            Matrix3d previousUcs = editor.CurrentUserCoordinateSystem;
            object ucsFollow = Acad.GetSystemVariable("UCSFOLLOW");
            ObjectId workingId = ObjectId.Null;
            bool complete = false;
            using (var previousView = editor.GetCurrentView())
            try
            {
                Acad.SetSystemVariable("UCSFOLLOW", 0);
                editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
                editor.Command("_.PLAN", "_World");
                Extents3d bounds;
                using (var tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
                {
                    var source = (PointCloudEx)tr.GetObject(sourceId, OpenMode.ForRead);
                    bounds = source.GeometricExtents;
                }
                var margin = (bounds.MaxPoint - bounds.MinPoint).Length * 0.08;
                var padding = new Vector3d(margin, margin, 0);
                editor.Command("_.ZOOM", "_Window", bounds.MinPoint - padding, bounds.MaxPoint + padding);
                Matrix3d? facade = PickFacadeFrame(editor);
                if (!facade.HasValue) return;

                var horizontal = HorizontalFrame(facade.Value.CoordinateSystem3d);
                editor.CurrentUserCoordinateSystem = horizontal;
                editor.Command("_.PLAN", "_Current");
                var horizontalBounds = bounds;
                horizontalBounds.TransformBy(horizontal.Inverse());
                ZoomWindow(editor, horizontalBounds.MinPoint.X - margin, horizontalBounds.MinPoint.Y - margin,
                    horizontalBounds.MaxPoint.X + margin, horizontalBounds.MaxPoint.Y + margin);
                var first = editor.GetPoint(Ui.Text("\nПервый угол полосы фасада на виде сверху: ", "\nFirst corner of the façade band in plan: "));
                if (first.Status != PromptStatus.OK) return;
                var second = editor.GetCorner(Ui.Text("\nПротивоположный угол полосы. Оставь откосы и нужную часть карниза: ", "\nOpposite corner of the band. Include the reveals and the part of the eaves you need: "), first.Value);
                if (second.Status != PromptStatus.OK) return;
                var a = new Point3d(first.Value.X, first.Value.Y, 0);
                var b = new Point3d(second.Value.X, second.Value.Y, 0);
                if (Math.Abs(a.X - b.X) < 1e-8 || Math.Abs(a.Y - b.Y) < 1e-8)
                {
                    editor.WriteMessage(Ui.Text("\nУ полосы должны быть ненулевые длина и глубина.", "\nThe band must have nonzero length and depth."));
                    return;
                }

                var settings = new PromptKeywordOptions(Ui.Text("\nБоковые виды: ", "\nSide views: "));
                AddRussianKeyword(settings.Keywords, "Both", "Оба");
                AddRussianKeyword(settings.Keywords, "Left", "Левый");
                AddRussianKeyword(settings.Keywords, "Right", "Правый");
                settings.Keywords.Default = "Both";
                var sides = editor.GetKeywords(settings);
                if (sides.Status != PromptStatus.OK && sides.Status != PromptStatus.None) return;

                var db = doc.Database;
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var working = CloneCloud(db, tr, sourceId);
                    workingId = working.ObjectId;
                    working.LayerId = db.LayerZero;
                    working.clearCropping();
                    working.CroppingInverted = false;
                    working.ShowCropped = true;
                    tr.Commit();
                }
                editor.Command("_.POINTCLOUDCROP", workingId, "_non", a, "_non", b, "_Inside");
                Matrix3d toFacade = facade.Value.Inverse() * horizontal;
                editor.CurrentUserCoordinateSystem = facade.Value;
                editor.Command("_.PLAN", "_Current");
                var crop = (a.TransformBy(toFacade), b.TransformBy(toFacade));
                string side = KeywordName(sides, "Both");
                complete = PlaceViews(doc, workingId, facade.Value, side != "Right", side != "Left", crop, sourceId);
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) when (ex.ErrorStatus == ErrorStatus.UserBreak)
            {
                // Escape cancels the setup before a drawing set is placed.
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                editor.WriteMessage(Ui.Text("\nПодрезка и раскладка прерваны. AutoCAD: ", "\nCropping and layout stopped. AutoCAD: ") + ex.ErrorStatus);
            }
            finally
            {
                if (!workingId.IsNull && workingId.IsValid && !workingId.IsErased)
                {
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        tr.GetObject(workingId, OpenMode.ForWrite).Erase();
                        tr.Commit();
                    }
                    if (complete) editor.Regen();
                }
                if (!complete)
                {
                    editor.CurrentUserCoordinateSystem = previousUcs;
                    editor.SetCurrentView(previousView);
                }
                Acad.SetSystemVariable("UCSFOLLOW", ucsFollow);
            }
        }

        [CommandMethod("FPPROJECT", CommandFlags.UsePickSet)]
        public void ProjectViews()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var ucs = editor.CurrentUserCoordinateSystem;
            var frame = ucs.CoordinateSystem3d;
            if (Math.Abs(frame.Yaxis.DotProduct(Vector3d.ZAxis) - 1) > 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nСначала задай вертикальную ПСК фасада и подрежь облако по глубине.", "\nSet a vertical façade UCS and crop the cloud by depth first."));
                return;
            }
            ObjectId sourceId = FindCloud(editor);
            if (sourceId.IsNull || !IsSourceCloud(doc, sourceId)) return;
            using (var view = editor.GetCurrentView())
            {
                bool complete = false;
                try { complete = PlaceViews(doc, sourceId, ucs, false, true, null, sourceId); }
                catch (Autodesk.AutoCAD.Runtime.Exception ex) when (ex.ErrorStatus == ErrorStatus.UserBreak) { }
                finally
                {
                    if (!complete)
                    {
                        editor.CurrentUserCoordinateSystem = ucs;
                        editor.SetCurrentView(view);
                    }
                }
            }
        }

        private static ObjectId FindLayoutSource(Document doc)
        {
            var implied = doc.Editor.SelectImplied();
            if (implied.Status == PromptStatus.OK && implied.Value.Count == 1)
            {
                var selected = implied.Value[0].ObjectId;
                if (selected.ObjectClass.DxfName == CloudDxfName && IsSourceCloud(doc, selected)) return selected;
            }
            var db = doc.Database;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                if (dict.Contains(SourceKey))
                {
                    var record = (Xrecord)tr.GetObject(dict.GetAt(SourceKey), OpenMode.ForRead);
                    using (var data = record.Data)
                    {
                        if (data.AsArray()[0].Value is ObjectId saved && Exists(saved))
                            return saved;
                    }
                }
                var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForRead);
                ObjectId onlySource = ObjectId.Null;
                foreach (ObjectId id in model)
                {
                    if (id.ObjectClass.DxfName != CloudDxfName) continue;
                    var cloud = (PointCloudEx)tr.GetObject(id, OpenMode.ForRead);
                    if (IsViewLayer(cloud.Layer)) continue;
                    if (!onlySource.IsNull)
                    {
                        onlySource = ObjectId.Null;
                        break;
                    }
                    onlySource = id;
                }
                if (!onlySource.IsNull) return onlySource;
            }
            var source = FindCloud(doc.Editor);
            return !source.IsNull && IsSourceCloud(doc, source) ? source : ObjectId.Null;
        }

        private static bool IsViewLayer(string name) =>
            name == FrontLayer || name == TopLayer || name == SideLayer || name == LeftLayer ||
            name == InteriorSliceLayer || name == LinkedCopyLayer;

        private static bool IsSourceCloud(Document doc, ObjectId id)
        {
            using (var tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
            {
                var source = (PointCloudEx)tr.GetObject(id, OpenMode.ForRead);
                if (!IsViewLayer(source.Layer)) return true;
            }
            doc.Editor.WriteMessage(Ui.Text("\nДля нового комплекта выбери исходное облако.", "\nSelect the source cloud to create a new set."));
            return false;
        }

        private static bool PlaceViews(Document doc, ObjectId sourceId, Matrix3d ucs, bool left, bool rightSide,
            (Point3d A, Point3d B)? crop, ObjectId originalId)
        {
            var db = doc.Database;
            var editor = doc.Editor;
            var frame = ucs.CoordinateSystem3d;
            Extents3d bounds;
            double right;
            double? commonHeight = null;
            double? commonY = null;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var cloud = (PointCloudEx)tr.GetObject(sourceId, OpenMode.ForRead);
                bounds = cloud.GeometricExtents;
                var original = (PointCloudEx)tr.GetObject(originalId, OpenMode.ForRead);
                right = original.GeometricExtents.MaxPoint.X;
                var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                if (dict.Contains(DatumKey))
                {
                    using (var data = ((Xrecord)tr.GetObject(dict.GetAt(DatumKey), OpenMode.ForRead)).Data)
                    {
                        TypedValue[] values = data.AsArray();
                        commonHeight = (double)values[0].Value;
                        if (values.Length > 1) commonY = (double)values[1].Value;
                    }
                }
            }

            Matrix3d worldToFacade = ucs.Inverse();
            var local = bounds;
            local.TransformBy(worldToFacade);
            if (crop.HasValue)
            {
                var (a, b) = crop.Value;
                var min = new Point3d(Math.Max(local.MinPoint.X, Math.Min(a.X, b.X)), local.MinPoint.Y,
                    Math.Max(local.MinPoint.Z, Math.Min(a.Z, b.Z)));
                var max = new Point3d(Math.Min(local.MaxPoint.X, Math.Max(a.X, b.X)), local.MaxPoint.Y,
                    Math.Min(local.MaxPoint.Z, Math.Max(a.Z, b.Z)));
                if (min.X >= max.X || min.Z >= max.Z)
                {
                    editor.WriteMessage(Ui.Text("\nПолоса вне границ облака. Укажи углы ближе к фасаду.", "\nThe band is outside the cloud bounds. Pick corners closer to the façade."));
                    return false;
                }
                local = new Extents3d(min, max);
            }
            double width = local.MaxPoint.X - local.MinPoint.X;
            double depth = local.MaxPoint.Z - local.MinPoint.Z;
            double viewHeight = local.MaxPoint.Y - local.MinPoint.Y;
            double gap = Math.Max(width, Math.Max(depth, viewHeight)) * 0.13;
            if (gap < 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nНе удалось определить габариты исходного облака.", "\nCould not determine the source cloud extents."));
                return false;
            }

            (Point3d Start, Point3d End)? datumSegment = null;
            double height;
            if (commonHeight.HasValue) height = commonHeight.Value;
            else
            {
                double padding = Math.Max(width, viewHeight) * 0.08;
                ZoomWindow(editor, local.MinPoint.X - padding, local.MinPoint.Y - padding,
                    local.MaxPoint.X + padding, local.MaxPoint.Y + padding);
                var datum = PickDatum(doc);
                if (!datum.HasValue) return false;
                (height, datumSegment) = datum.Value;
            }

            // Use existing underlays to place each subsequent set to the right.
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForRead);
                foreach (ObjectId id in model)
                {
                    if (id.ObjectClass.DxfName != "LINE") continue;
                    var datum = (Line)tr.GetObject(id, OpenMode.ForRead);
                    if (datum.Layer == DatumLayer)
                        right = Math.Max(right, Math.Max(datum.StartPoint.X, datum.EndPoint.X));
                }
            }
            double lineY = commonY ?? bounds.MinPoint.Y;
            double originY = lineY - (height - frame.Origin.Z);
            double topY = originY + local.MaxPoint.Y + gap + local.MaxPoint.Z;
            double suggestedX = right + gap + (left ? depth + gap : 0);
            double? chosenX = PickLayoutPosition(editor, local, suggestedX, lineY, originY, topY, gap, left, rightSide);
            if (!chosenX.HasValue) return false;
            double originX = chosenX.Value - local.MinPoint.X;
            double leftX = originX + local.MinPoint.X - gap - local.MaxPoint.Z;
            double rightX = originX + local.MaxPoint.X + gap + local.MaxPoint.Z;
            double firstX = left ? leftX + local.MinPoint.Z : originX + local.MinPoint.X;
            double lastX = rightSide ? rightX - local.MinPoint.Z : originX + local.MaxPoint.X;
            var front = Projection(new Point3d(originX, originY, -local.MaxPoint.Z - gap),
                Vector3d.XAxis, Vector3d.YAxis, Vector3d.ZAxis);
            var top = Projection(new Point3d(originX, topY, -local.MaxPoint.Y - gap),
                Vector3d.XAxis, Vector3d.ZAxis, Vector3d.YAxis.Negate());

            try
            {
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var frontTransform = front * worldToFacade;
                    var topTransform = top * worldToFacade;
                    var frontCopy = AddCloudView(db, tr, sourceId, FrontLayer, frontTransform);
                    var topCopy = AddCloudView(db, tr, sourceId, TopLayer, topTransform);
                    var related = new System.Collections.Generic.List<(PointCloudEx Cloud, Matrix3d WorldFromFront)>
                    {
                        (topCopy, topTransform * frontTransform.Inverse())
                    };
                    if (left)
                    {
                        var side = Projection(new Point3d(leftX, originY, local.MinPoint.X - gap),
                            Vector3d.ZAxis.Negate(), Vector3d.YAxis, Vector3d.XAxis);
                        var transform = side * worldToFacade;
                        related.Add((AddCloudView(db, tr, sourceId, LeftLayer, transform),
                            transform * frontTransform.Inverse()));
                    }
                    if (rightSide)
                    {
                        var side = Projection(new Point3d(rightX, originY, -local.MaxPoint.X - gap),
                            Vector3d.ZAxis, Vector3d.YAxis, Vector3d.XAxis.Negate());
                        var transform = side * worldToFacade;
                        related.Add((AddCloudView(db, tr, sourceId, SideLayer, transform),
                            transform * frontTransform.Inverse()));
                    }
                    var frontBounds = local;
                    frontBounds.TransformBy(front);
                    RememberRelatedViews(tr, frontCopy, related, frontBounds);
                    if (datumSegment.HasValue) WriteDatumSegment(db, tr, datumSegment.Value);

                    var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
                    var datumLayer = GetLayer(db, tr, DatumLayer, 1);
                    using (var datum = new Line(new Point3d(firstX - gap / 4, lineY, 0),
                        new Point3d(lastX + gap / 4, lineY, 0)))
                    {
                        datum.LayerId = datumLayer;
                        model.AppendEntity(datum);
                        tr.AddNewlyCreatedDBObject(datum, true);
                    }
                    using (var tick = new Line(new Point3d(chosenX.Value, lineY - gap / 15, 0),
                        new Point3d(chosenX.Value, lineY + gap / 15, 0)) { LayerId = datumLayer })
                    {
                        model.AppendEntity(tick);
                        tr.AddNewlyCreatedDBObject(tick, true);
                    }
                    var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
                    if (!commonY.HasValue) WriteDatum(tr, dict, height, lineY);
                    using (var data = new ResultBuffer(new TypedValue((int)DxfCode.SoftPointerId, originalId)))
                    {
                        if (dict.Contains(SourceKey))
                            ((Xrecord)tr.GetObject(dict.GetAt(SourceKey), OpenMode.ForWrite)).Data = data;
                        else
                        {
                            using (var record = new Xrecord { Data = data })
                            {
                                dict.SetAt(SourceKey, record);
                                tr.AddNewlyCreatedDBObject(record, true);
                            }
                        }
                    }
                    tr.Commit();
                }
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                editor.WriteMessage(Ui.Text("\nКомплект видов не создан. AutoCAD: ", "\nView set not created. AutoCAD: ") + ex.ErrorStatus);
                return false;
            }
            catch (InvalidOperationException ex)
            {
                editor.WriteMessage("\n" + ex.Message);
                return false;
            }

            editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
            editor.Command("_.PLAN", "_World");
            var lower = new Point3d(firstX - gap / 2,
                Math.Min(originY + local.MinPoint.Y, lineY) - gap / 2, 0);
            var upper = new Point3d(lastX + gap / 2,
                Math.Max(topY - local.MinPoint.Z, lineY) + gap / 2, 0);
            editor.Command("_.ZOOM", "_Window", lower, upper);
            editor.WriteMessage(Ui.Text($"\nВерхний вид над фасадом. Боковые виды и фасад на общей отметке МСК {height:G12}.", $"\nThe top view is above the façade. The side views and façade share WCS elevation {height:G12}."));
            return true;
        }

        private static Matrix3d Projection(Point3d origin, Vector3d x, Vector3d y, Vector3d z) =>
            Matrix3d.AlignCoordinateSystem(Point3d.Origin, Vector3d.XAxis, Vector3d.YAxis, Vector3d.ZAxis,
                origin, x, y, z);

        private static PointCloudEx AddCloudView(Database db, Transaction tr, ObjectId source, string layer, Matrix3d transform)
        {
            var copy = CloneCloud(db, tr, source);
            if (!copy.TransformBy(transform))
                throw new InvalidOperationException(Ui.Text("AutoCAD не смог повернуть копию RCP. Комплект видов не создан.", "AutoCAD could not rotate the RCP copy. The view set was not created."));
            copy.LayerId = GetLayer(db, tr, layer, 7);
            var record = (LayerTableRecord)tr.GetObject(copy.LayerId, OpenMode.ForWrite);
            record.IsOff = false;
            return copy;
        }

        private static PointCloudEx CloneCloud(Database db, Transaction tr, ObjectId source)
        {
            var mapping = new IdMapping();
            db.DeepCloneObjects(new ObjectIdCollection(new[] { source }), db.CurrentSpaceId, mapping, false);
            return (PointCloudEx)tr.GetObject(mapping[source].Value, OpenMode.ForWrite);
        }

        [CommandMethod("FPVIEWS")]
        public void ToggleViews()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var db = doc.Database;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var table = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                if (!table.Has(FrontLayer))
                {
                    doc.Editor.WriteMessage(Ui.Text("\nСначала разложи виды облака командой FPPROJECT.", "\nUse FPPROJECT to lay out the cloud views first."));
                    return;
                }
                bool turnOff = !((LayerTableRecord)tr.GetObject(table[FrontLayer], OpenMode.ForRead)).IsOff;
                foreach (string name in new[] { FrontLayer, TopLayer, SideLayer, LeftLayer })
                {
                    if (!table.Has(name)) continue;
                    ((LayerTableRecord)tr.GetObject(table[name], OpenMode.ForWrite)).IsOff = turnOff;
                }
                tr.Commit();
            }
            doc.Editor.Regen();
        }

        [CommandMethod("FPGUIDE")]
        public void Guide()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            var options = new PromptKeywordOptions(Ui.Text("\nНаправление: ", "\nDirection: "));
            options.Keywords.Add("Vertical");
            options.Keywords.Add("Horizontal");
            options.AllowNone = false;
            var direction = editor.GetKeywords(options);
            if (direction.Status != PromptStatus.OK) return;
            bool vertical = direction.StringResult == "Vertical";
            var point = editor.GetPoint(vertical ? Ui.Text("\nУкажи край проёма на виде сверху: ", "\nPick the edge of the opening in the top view: ")
                : Ui.Text("\nУкажи нижнюю или верхнюю грань проёма на боковом виде: ", "\nPick the lower or upper edge of the opening in a side view: "));
            if (point.Status != PromptStatus.OK) return;
            var position = point.Value.TransformBy(editor.CurrentUserCoordinateSystem);
            var db = doc.Database;
            using (var tr = db.TransactionManager.StartTransaction())
            using (var guide = new Xline())
            {
                guide.BasePoint = new Point3d(position.X, position.Y, 0);
                guide.UnitDir = vertical ? Vector3d.YAxis : Vector3d.XAxis;
                guide.LayerId = GetLayer(db, tr, GuidesLayer, 4);
                var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
                model.AppendEntity(guide);
                tr.AddNewlyCreatedDBObject(guide, true);
                tr.Commit();
            }
        }

        [CommandMethod("FPOPENING")]
        public void RectangularOpening()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            string[] prompts = {
                Ui.Text("\nНа верхнем виде укажи левую наружную грань проёма: ", "\nPick the opening's outer left edge in the top view: "),
                Ui.Text("\nНа верхнем виде укажи правую наружную грань проёма: ", "\nPick the opening's outer right edge in the top view: "),
                Ui.Text("\nНа боковом виде укажи низ наружного проёма: ", "\nPick the bottom of the outer opening in a side view: "),
                Ui.Text("\nНа боковом виде укажи верх наружного проёма: ", "\nPick the top of the outer opening in a side view: ")
            };
            var points = new Point3d[4];
            using var markers = new PickMarkers();
            int count = 0;
            while (true)
            {
                var options = new PromptPointOptions(count == points.Length
                    ? Ui.Text("\nEnter — построить проём: ", "\nPress Enter to draw the opening: ")
                    : prompts[count])
                    { AllowNone = count == points.Length };
                AddUndoPointKeyword(options, count);
                var result = editor.GetPoint(options);
                if (result.Status == PromptStatus.None) break;
                if (result.Status == PromptStatus.Keyword)
                {
                    count--;
                    markers.RemoveLast();
                    continue;
                }
                if (result.Status != PromptStatus.OK) return;
                if (count == points.Length) continue;
                bool zeroWidth = count == 1 && Math.Abs(result.Value.X - points[0].X) < 1e-8;
                bool zeroHeight = count == 3 && Math.Abs(result.Value.Y - points[2].Y) < 1e-8;
                if (zeroWidth || zeroHeight)
                {
                    editor.WriteMessage(Ui.Text("\nВыбери другую грань проёма.", "\nPick the other edge of the opening."));
                    continue;
                }
                points[count++] = result.Value;
                markers.Add(editor, result.Value);
            }
            markers.Dispose();
            double left = Math.Min(points[0].X, points[1].X);
            double right = Math.Max(points[0].X, points[1].X);
            double low = Math.Min(points[2].Y, points[3].Y);
            double high = Math.Max(points[2].Y, points[3].Y);
            var db = doc.Database;
            using (var tr = db.TransactionManager.StartTransaction())
            using (var outline = new Polyline(4))
            {
                outline.SetDatabaseDefaults(db);
                outline.AddVertexAt(0, new Point2d(left, low), 0, 0, 0);
                outline.AddVertexAt(1, new Point2d(right, low), 0, 0, 0);
                outline.AddVertexAt(2, new Point2d(right, high), 0, 0, 0);
                outline.AddVertexAt(3, new Point2d(left, high), 0, 0, 0);
                outline.Closed = true;
                var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
                model.AppendEntity(outline);
                tr.AddNewlyCreatedDBObject(outline, true);
                tr.Commit();
            }
            editor.WriteMessage(Ui.Text($"\nПроём: {right - left:G8} × {high - low:G8} ед. DWG.", $"\nOpening: {right - left:G8} × {high - low:G8} drawing units."));
        }

        private static ObjectId GetLayer(Database db, Transaction tr, string name, short color)
        {
            var table = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (table.Has(name)) return table[name];
            table.UpgradeOpen();
            using (var layer = new LayerTableRecord
            {
                Name = name,
                Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, color),
                IsPlottable = false
            })
            {
                ObjectId id = table.Add(layer);
                tr.AddNewlyCreatedDBObject(layer, true);
                return id;
            }
        }

        [CommandMethod("FPSTYLE", CommandFlags.UsePickSet)]
        public void Style()
        {
            var editor = Acad.DocumentManager.MdiActiveDocument.Editor;
            var options = new PromptKeywordOptions(Ui.Text("\nРежим раскраски: ", "\nColor mode: "));
            options.Keywords.Add("RGB");
            options.Keywords.Add("Intensity");
            options.Keywords.Add("Height");
            options.AllowNone = false;
            var mode = editor.GetKeywords(options);
            if (mode.Status != PromptStatus.OK) return;
            EditCloud(cloud =>
            {
                if (mode.StringResult == "Intensity" &&
                    cloud.HasProperty(PointCloudProperty.Intensity) == PointCloudPropertyState.None)
                {
                    editor.WriteMessage(Ui.Text("\nВ выбранном облаке отсутствуют значения интенсивности. Доступны RGB и цвет по высоте.", "\nThe selected cloud has no intensity values. RGB and elevation coloring are available."));
                    return false;
                }
                cloud.Stylization = mode.StringResult == "Intensity" ? PointCloudStylizationType.IntensityRamp
                    : mode.StringResult == "Height" ? PointCloudStylizationType.HeightRamp
                    : PointCloudStylizationType.TrueColor;
                return true;
            });
        }

        [CommandMethod("FPALPHA", CommandFlags.UsePickSet)]
        public void Opacity()
        {
            int? value = ReadInteger(Ui.Text("\nПрозрачность в процентах", "\nTransparency percentage"), 0, 90);
            if (!value.HasValue) return;
            int alpha = (int)Math.Round(255.0 * (100 - value.Value) / 100);
            if (EditCloud(cloud =>
            {
                cloud.Transparency = new Transparency((byte)alpha);
                return true;
            }))
            {
                Acad.SetSystemVariable("TRANSPARENCYDISPLAY", 1);
                Acad.DocumentManager.MdiActiveDocument.Editor.Regen();
            }
        }

        [CommandMethod("FPPOSIZE")]
        public void PointSize() => SetInteger("POINTCLOUDPOINTSIZE", Ui.Text("\nРазмер точек в пикселях", "\nPoint size in pixels"));

        [CommandMethod("FPLOD")]
        public void LevelOfDetail() => SetInteger("POINTCLOUDLOD", Ui.Text("\nУровень детализации", "\nLevel of detail"));

        private static void SetInteger(string variable, string label)
        {
            int? value = ReadInteger(label, 1, 10);
            if (!value.HasValue) return;
            Acad.SetSystemVariable(variable, value.Value);
            Acad.DocumentManager.MdiActiveDocument.Editor.Regen();
        }

        private static int? ReadInteger(string label, int min, int max)
        {
            var options = new PromptIntegerOptions($"{label}, {min}–{max}: ")
            {
                LowerLimit = min,
                UpperLimit = max
            };
            var answer = Acad.DocumentManager.MdiActiveDocument.Editor.GetInteger(options);
            return answer.Status == PromptStatus.OK ? answer.Value : (int?)null;
        }

        [CommandMethod("FPCROPTOGGLE", CommandFlags.UsePickSet)]
        public void ToggleCrop()
        {
            EditCloud(cloud =>
            {
                cloud.ShowCropped = !cloud.ShowCropped;
                return true;
            });
        }

        private static bool EditCloud(Func<PointCloudEx, bool> edit)
        {
            var document = Acad.DocumentManager.MdiActiveDocument;
            var editor = document.Editor;
            if (!InModel(editor)) return false;
            ObjectId id = FindCloud(editor);
            if (id.IsNull) return false;

            using (var transaction = document.Database.TransactionManager.StartTransaction())
            {
                var cloud = (PointCloudEx)transaction.GetObject(id, OpenMode.ForRead);
                var layer = (LayerTableRecord)transaction.GetObject(cloud.LayerId, OpenMode.ForRead);
                if (layer.IsLocked)
                {
                    editor.WriteMessage(Ui.Text("\nСлой облака заблокирован. Разблокируй слой и повтори команду.", "\nThe point-cloud layer is locked. Unlock it and run the command again."));
                    return false;
                }
                cloud.UpgradeOpen();
                if (!edit(cloud)) return false;
                transaction.Commit();
            }
            editor.Regen();
            return true;
        }

        private static ObjectId FindCloud(Editor editor)
        {
            var filter = new SelectionFilter(new[] { new TypedValue((int)DxfCode.Start, CloudDxfName) });
            var selection = editor.SelectImplied();
            ObjectId id = ObjectId.Null;
            if (selection.Status == PromptStatus.OK && selection.Value.Count == 1)
            {
                ObjectId candidate = selection.Value[0].ObjectId;
                if (candidate.ObjectClass.DxfName == CloudDxfName) id = candidate;
            }
            if (id.IsNull)
            {
                selection = editor.SelectAll(filter);
                if (selection.Status == PromptStatus.OK && selection.Value.Count == 1)
                    id = selection.Value[0].ObjectId;
            }
            if (id.IsNull)
            {
                var options = new PromptEntityOptions(Ui.Text("\nВыбери облако точек RCP / RCS: ", "\nSelect an RCP or RCS point cloud: "));
                options.SetRejectMessage(Ui.Text("\nНужно выбрать облако точек RCP / RCS.", "\nAn RCP or RCS point cloud is required."));
                options.AddAllowedClass(typeof(PointCloudEx), true);
                var answer = editor.GetEntity(options);
                if (answer.Status != PromptStatus.OK) return ObjectId.Null;
                id = answer.ObjectId;
            }
            return id;
        }

        [CommandMethod("FPTRACE")]
        public void TracePolyline()
        {
            Acad.DocumentManager.MdiActiveDocument?.SendStringToExecute("_.PLINE\n", true, false, false);
        }

        private static void AddUndoPointKeyword(PromptPointOptions options, int count)
        {
            if (count > 0) AddRussianKeyword(options.Keywords, "Undo", "Отменить");
        }

        private static bool InModel(Editor editor)
        {
            if (Convert.ToInt32(Acad.GetSystemVariable("TILEMODE")) == 1) return true;
            editor.WriteMessage(Ui.Text("\nПерейди на вкладку «Модель».", "\nSwitch to the Model tab."));
            return false;
        }

        private static bool InProjectionView(Editor editor)
        {
            if (!InModel(editor)) return false;
            using (var view = editor.GetCurrentView())
            {
                if (editor.CurrentUserCoordinateSystem.IsEqualTo(Matrix3d.Identity) &&
                    view.ViewDirection.GetNormal().DotProduct(Vector3d.ZAxis) >= 1 - 1e-8)
                    return true;
            }
            editor.WriteMessage(Ui.Text("\nОткрой разложенные виды сверху в мировой системе координат.", "\nOpen the laid-out views in World top view."));
            return false;
        }
    }

    internal sealed class PalettePage : UserControl
    {
        private readonly ToolTip toolTip = new ToolTip { AutoPopDelay = 16000, InitialDelay = 450, ReshowDelay = 140 };
        private readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>();
        private readonly HashSet<TableLayoutPanel> sectionInputs = new();
        private readonly FlowLayoutPanel content;
        private static readonly Color ButtonColor = Color.FromArgb(53, 65, 73);

        public PalettePage()
        {
            Dock = DockStyle.Fill;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            content = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = System.Windows.Forms.FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                Padding = new Padding(8),
                BackColor = Color.FromArgb(34, 41, 46),
                Font = new Font("Segoe UI", 10.5F)
            };
            Controls.Add(content);
            content.Resize += (_, __) => ResizeRows();
            DpiChangedAfterParent += (_, __) => ResizeRows();
        }

        public void Action(string label, string macro, string icon, string help, System.Action action = null)
        {
            Button button = MakeButton(label);
            button.Height = 36;
            button.Image = Icon(icon);
            button.ImageAlign = ContentAlignment.MiddleLeft;
            button.TextImageRelation = TextImageRelation.ImageBeforeText;
            button.Padding = new Padding(6, 0, 0, 0);
            button.Click += (_, __) => { if (action == null) Run(macro); else action(); };
            toolTip.SetToolTip(button, WrapHelp(help, macro));
            content.Controls.Add(button);
            ResizeRows();
        }

        public void AddList(Control control, string help)
        {
            if (control is ListBox list) list.HorizontalScrollbar = true;
            toolTip.SetToolTip(control, help);
            content.Controls.Add(control);
            ResizeRows();
        }

        public Label AddReadout(string caption)
        {
            var label = new Label
            {
                Text = caption,
                AutoSize = true,
                ForeColor = Color.Gainsboro,
                Margin = new Padding(3, 4, 3, 4),
                UseMnemonic = false
            };
            content.Controls.Add(label);
            ResizeRows();
            return label;
        }

        public CheckBox AddCheck(string caption, bool value, Action<bool> changed)
        {
            var check = new CheckBox
            {
                Text = caption, Checked = value, Height = 30,
                ForeColor = Color.Gainsboro, Margin = new Padding(3), UseMnemonic = false
            };
            check.CheckedChanged += (_, __) => changed(check.Checked);
            content.Controls.Add(check);
            ResizeRows();
            return check;
        }

        public (Control Row, Label Caption, TextBox Field, Button[] Buttons) SectionInput(string label, string help,
            params (string Caption, System.Action<string> Run)[] actions)
        {
            var row = new TableLayoutPanel
            {
                ColumnCount = actions.Length + 2,
                Height = 50,
                Margin = new Padding(0, 3, 0, 3)
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 31));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));
            var caption = new Label
            {
                Dock = DockStyle.Fill,
                Text = label,
                ForeColor = Color.Gainsboro,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false
            };
            caption.TextChanged += (_, __) => ResizeRows();
            var field = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, AccessibleName = label };
            row.Controls.Add(caption, 0, 0);
            row.Controls.Add(field, 1, 0);
            toolTip.SetToolTip(caption, help);
            toolTip.SetToolTip(field, help);
            var buttons = new Button[actions.Length];
            for (int i = 0; i < actions.Length; i++)
            {
                var (name, action) = actions[i];
                var button = MakeButton(name);
                button.Dock = DockStyle.Fill;
                button.Margin = new Padding(2, 1, 2, 1);
                button.TextAlign = ContentAlignment.MiddleCenter;
                button.Click += (_, __) => action(field.Text);
                toolTip.SetToolTip(button, help);
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33f / actions.Length));
                row.Controls.Add(button, i + 2, 0);
                buttons[i] = button;
            }
            if (actions.Length == 1)
                field.KeyDown += (_, e) =>
                {
                    if (e.KeyCode != Keys.Enter) return;
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    actions[0].Run(field.Text);
                };
            sectionInputs.Add(row);
            content.Controls.Add(row);
            ResizeRows();
            return (row, caption, field, buttons);
        }

        public void NumericAction(string label, string unit, int min, int max, int value, string command,
            string icon, string help)
        {
            var row = new TableLayoutPanel
            {
                ColumnCount = 4,
                Height = 52,
                Margin = new Padding(0, 3, 0, 3),
                BackColor = Color.FromArgb(34, 41, 46)
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 21));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 47));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 23));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
            var picture = new Label { Image = Icon(icon), ImageAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill };
            var caption = new Label
            {
                Text = unit.Length == 0 ? label : $"{label}, {unit}",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.WhiteSmoke,
                UseMnemonic = false
            };
            var field = new NumericUpDown { Minimum = min, Maximum = max, Value = value, Anchor = AnchorStyles.Left | AnchorStyles.Right };
            var button = MakeButton(Ui.Text("Задать", "Set"));
            button.Dock = DockStyle.Fill;
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.Padding = new Padding(0);
            button.Click += (_, __) => Run(command + " " + field.Value.ToString(CultureInfo.InvariantCulture));
            string hint = WrapHelp(help, command);
            toolTip.SetToolTip(picture, hint);
            toolTip.SetToolTip(caption, hint);
            toolTip.SetToolTip(field, hint);
            toolTip.SetToolTip(button, hint);
            row.Controls.Add(picture, 0, 0);
            row.Controls.Add(caption, 1, 0);
            row.Controls.Add(field, 2, 0);
            row.Controls.Add(button, 3, 0);
            content.Controls.Add(row);
            ResizeRows();
        }

        private static Button MakeButton(string label)
        {
            var button = new Button
            {
                Text = label,
                ForeColor = Color.WhiteSmoke,
                BackColor = ButtonColor,
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 2, 0, 2),
                UseMnemonic = false
            };
            button.FlatAppearance.BorderColor = Color.FromArgb(75, 96, 106);
            return button;
        }

        private Bitmap Icon(string glyph)
        {
            if (icons.TryGetValue(glyph, out var image)) return image;
            image = new Bitmap(23, 18);
            using (var graphics = Graphics.FromImage(image))
            using (var font = new Font("Segoe UI Symbol", 10F))
            using (var brush = new SolidBrush(Color.FromArgb(135, 206, 231)))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                graphics.DrawString(glyph, font, brush, new RectangleF(0, 0, 19, 18), format);
            }
            icons.Add(glyph, image);
            return image;
        }

        private static string WrapHelp(string help, string macro)
        {
            var result = new System.Text.StringBuilder();
            int width = 0;
            foreach (string word in help.Split(' '))
            {
                if (width > 0 && width + word.Length > 52)
                {
                    result.AppendLine();
                    width = 0;
                }
                if (width > 0) result.Append(' ');
                result.Append(word);
                width += word.Length + 1;
            }
            return result.AppendLine().AppendLine().Append(macro).ToString();
        }

        private void ResizeRows()
        {
            int width = content.Width - content.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth;
            if (width <= 0) return;

            foreach (Control row in content.Controls)
            {
                int rowWidth = Math.Max(1, width - row.Margin.Horizontal);
                if (row is Label { AutoSize: true })
                {
                    row.MaximumSize = new Size(rowWidth, 0);
                    continue;
                }

                if (row is TableLayoutPanel table)
                {
                    bool sectionInput = sectionInputs.Contains(table);
                    table.Width = sectionInput ? Math.Min(rowWidth, ScalePixels(420)) : rowWidth;
                    int height = ScalePixels(sectionInput ? 50 : 44);
                    foreach (Control cell in table.Controls)
                    {
                        if (cell is Label { Image: null } or Button)
                            height = Math.Max(height, TextHeight(cell, 10) + cell.Margin.Vertical);
                    }
                    table.Height = height;
                    continue;
                }

                row.Width = rowWidth;
                if (row is Button button)
                {
                    int iconWidth = button.Image?.Width ?? 0;
                    row.Height = Math.Max(ScalePixels(36), TextHeight(button, iconWidth + 12));
                }
                else if (row is CheckBox)
                    row.Height = Math.Max(ScalePixels(30), TextHeight(row, ScalePixels(22)));
            }
        }

        private int TextHeight(Control control, int reservedWidth)
        {
            int textWidth = Math.Max(1, control.Width - control.Padding.Horizontal - reservedWidth);
            const TextFormatFlags flags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;
            int textHeight = TextRenderer.MeasureText(control.Text, control.Font, new Size(textWidth, int.MaxValue), flags).Height;
            return textHeight + control.Padding.Vertical + ScalePixels(10);
        }

        private int ScalePixels(int pixels) => (int)Math.Ceiling(pixels * DeviceDpi / 96d);

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            toolTip.Dispose();
            foreach (var image in icons.Values) image.Dispose();
        }

        internal static void Run(string macro)
        {
            var document = Acad.DocumentManager.MdiActiveDocument;
            if (document == null) return;
            if (!document.Editor.IsQuiescent)
            {
                document.Editor.WriteMessage(Ui.Text("\nЗаверши текущую команду или нажми Esc.", "\nFinish the current command or press Esc."));
                return;
            }
            document.SendStringToExecute(macro + "\n", true, false, false);
        }
    }
}
