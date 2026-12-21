using System;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string SheetKey = "MOONCAD_PDF_SHEET";
        private const double BindingMargin = 20;
        private const double SheetMargin = 5;
        private const double StampSpace = 55;
        private const double ViewPadding = 3;
        private const double ViewTitleSpace = 9;

        private readonly record struct SheetSize(double Width, double Height)
        {
            public bool Fits(Point2d lowerLeft, double width, double height) =>
                lowerLeft.X >= BindingMargin && lowerLeft.Y >= SheetMargin + StampSpace &&
                lowerLeft.X + width <= Width - SheetMargin && lowerLeft.Y + height <= Height - SheetMargin;
        }

        [CommandMethod("FPSPDSSHEET")]
        public void NewDraftSheet() => PlaceDraftView(true);

        [CommandMethod("FPSPDSVIEW")]
        public void AddDraftView() => PlaceDraftView(false);

        private static void PlaceDraftView(bool newSheet)
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            var first = editor.GetPoint(Ui.Text("\nПервый угол участка модели для листа: ", "\nFirst corner of the model area for the sheet: "));
            if (first.Status != PromptStatus.OK) return;
            var second = editor.GetCorner(Ui.Text("\nПротивоположный угол. Захвати размеры и отметки: ",
                "\nOpposite corner. Include dimensions and level marks: "), first.Value);
            if (second.Status != PromptStatus.OK) return;
            double width = Math.Abs(second.Value.X - first.Value.X);
            double height = Math.Abs(second.Value.Y - first.Value.Y);
            if (width < 1e-8 || height < 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nРамка вида должна иметь ширину и высоту.", "\nThe view area needs nonzero width and height."));
                return;
            }
            if (PromptDraftScale(editor, doc.Database, false) is not DraftScale scale) return;
            var title = editor.GetString(new PromptStringOptions(Ui.Text("\nНаименование вида (Enter — только масштаб): ",
                "\nView title (Enter for scale only): ")) { AllowSpaces = true });
            if (title.Status != PromptStatus.OK && title.Status != PromptStatus.None) return;
            var name = editor.GetString(new PromptStringOptions(newSheet
                ? Ui.Text("\nИмя нового листа: ", "\nName of the new layout: ")
                : Ui.Text("\nИмя существующего листа MoonCAD: ", "\nName of the existing MoonCAD layout: ")) { AllowSpaces = true });
            if (name.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(name.StringResult)) return;
            string layoutName = name.StringResult.Trim();
            string drawingTitle = title.Status == PromptStatus.OK ? title.StringResult.Trim() : "";
            string modelTab = LayoutManager.Current.CurrentLayout;
            var manager = LayoutManager.Current;
            var db = doc.Database;
            double paperWidth = width * scale.PaperPerUnit + 2 * ViewPadding;
            double viewHeight = height * scale.PaperPerUnit + 2 * ViewPadding;
            double paperHeight = viewHeight + ViewTitleSpace;
            var modelCenter = new Point2d(first.Value.X + (second.Value.X - first.Value.X) / 2,
                first.Value.Y + (second.Value.Y - first.Value.Y) / 2);
            ObjectId layoutId = ObjectId.Null;
            bool created = false, committed = false;

            try
            {
                if (manager.LayoutExists(layoutName) == newSheet)
                {
                    editor.WriteMessage(newSheet
                        ? Ui.Text("\nЛист с таким именем уже есть. Для добавления вида используй FPSPDSVIEW.", "\nThis layout already exists. Use FPSPDSVIEW to add a view.")
                        : Ui.Text("\nЛист с таким именем не найден.", "\nNo layout has that name."));
                    return;
                }

                SheetSize sheet;
                Point2d lowerLeft;
                using var settings = new PlotSettings(false);
                if (newSheet)
                {
                    if (!SetPdfPage(editor, settings, out sheet)) return;
                    lowerLeft = new Point2d(BindingMargin + (sheet.Width - BindingMargin - SheetMargin - paperWidth) / 2,
                        SheetMargin + StampSpace + (sheet.Height - 2 * SheetMargin - StampSpace - paperHeight) / 2);
                    if (!ViewFits(editor, sheet, lowerLeft, paperWidth, paperHeight)) return;
                    layoutId = manager.CreateLayout(layoutName);
                    created = true;
                    manager.CurrentLayout = layoutName;
                    if (Convert.ToInt32(Acad.GetSystemVariable("CVPORT")) != 1) editor.SwitchToPaperSpace();
                }
                else
                {
                    layoutId = manager.GetLayoutId(layoutName);
                    if (!TryReadSheetSize(db, layoutId, out sheet))
                    {
                        editor.WriteMessage(Ui.Text("\nДля добавления вида выбери лист, созданный командой FPSPDSSHEET.",
                            "\nTo add a view, select a layout created with FPSPDSSHEET."));
                        return;
                    }
                    manager.CurrentLayout = layoutName;
                    if (Convert.ToInt32(Acad.GetSystemVariable("CVPORT")) != 1) editor.SwitchToPaperSpace();
                    var placement = editor.GetPoint(Ui.Text("\nЛевый нижний угол вида на листе, включая подпись: ",
                        "\nLower-left corner of the view on the layout, including its title: "));
                    if (placement.Status != PromptStatus.OK) return;
                    var position = placement.Value.TransformBy(editor.CurrentUserCoordinateSystem);
                    lowerLeft = new Point2d(position.X, position.Y);
                    if (!ViewFits(editor, sheet, lowerLeft, paperWidth, paperHeight)) return;
                }

                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var layout = (Layout)tr.GetObject(layoutId, OpenMode.ForWrite);
                    var space = (BlockTableRecord)tr.GetObject(layout.BlockTableRecordId, OpenMode.ForWrite);
                    if (created)
                    {
                        layout.CopyFrom(settings);
                        SaveSheetSize(layout, tr, sheet);
                        AddSheetFrame(db, tr, space, sheet);
                        foreach (ObjectId id in space)
                            if (tr.GetObject(id, OpenMode.ForRead) is Viewport { Number: > 1 } defaultView)
                            {
                                defaultView.UpgradeOpen();
                                defaultView.Erase();
                            }
                    }

                    var borderLayer = GetLayer(db, tr, "MC-VIEWPORTS", 8);
                    var layer = (LayerTableRecord)tr.GetObject(borderLayer, OpenMode.ForWrite);
                    layer.IsPlottable = false;
                    using var viewport = new Viewport();
                    viewport.SetDatabaseDefaults(db);
                    viewport.LayerId = borderLayer;
                    viewport.Width = paperWidth;
                    viewport.Height = viewHeight;
                    viewport.CenterPoint = new Point3d(lowerLeft.X + paperWidth / 2, lowerLeft.Y + ViewTitleSpace + viewHeight / 2, 0);
                    AppendDraftEntity(space, tr, viewport);
                    viewport.ViewDirection = Vector3d.ZAxis;
                    viewport.ViewTarget = Point3d.Origin;
                    viewport.TwistAngle = 0;
                    viewport.ViewCenter = modelCenter;
                    viewport.ViewHeight = viewHeight / scale.PaperPerUnit;
                    viewport.CustomScale = scale.PaperPerUnit;
                    viewport.GridOn = false;
                    viewport.Locked = true;
                    viewport.On = true;
                    AddSheetViewTitle(db, tr, space, lowerLeft, paperWidth, drawingTitle, scale.Denominator);
                    tr.Commit();
                    committed = true;
                }
                manager.CurrentLayout = layoutName;
                if (created) editor.Command("_.ZOOM", "_Extents");
                editor.WriteMessage(Ui.Text($"\nВид на листе «{layoutName}» в масштабе 1:{scale.Denominator}.",
                    $"\nView on layout '{layoutName}' at 1:{scale.Denominator}."));
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                editor.WriteMessage(Ui.Text("\nНе удалось настроить вид на листе. ", "\nCould not configure the layout view. ") + ex.Message);
            }
            finally
            {
                if (!committed)
                {
                    if (manager.CurrentLayout != modelTab) manager.CurrentLayout = modelTab;
                    if (created) manager.DeleteLayout(layoutName);
                }
            }
        }

        private static bool ViewFits(Editor editor, SheetSize sheet, Point2d lowerLeft, double width, double height)
        {
            if (sheet.Fits(lowerLeft, width, height)) return true;
            editor.WriteMessage(Ui.Text(
                $"\nВид занимает {width:F1} × {height:F1} мм и выходит за рабочее поле. Выбери больший лист, меньший масштаб или другое место.",
                $"\nThe {width:F1} × {height:F1} mm view extends beyond the drawing area. Choose a larger sheet, smaller scale or another location."));
            return false;
        }

        private static bool SetPdfPage(Editor editor, PlotSettings settings, out SheetSize sheet)
        {
            sheet = default;
            var formatPrompt = new PromptKeywordOptions(Ui.Text("\nФормат листа: ", "\nPaper format: ")) { AllowNone = true };
            foreach (var name in new[] { "A4", "A3", "A2", "A1", "A0" }) formatPrompt.Keywords.Add(name);
            formatPrompt.Keywords.Default = "A3";
            var formatResult = editor.GetKeywords(formatPrompt);
            if (formatResult.Status != PromptStatus.OK && formatResult.Status != PromptStatus.None) return false;
            string format = KeywordName(formatResult, "A3");
            var orientation = new PromptKeywordOptions(Ui.Text("\nОриентация листа: ", "\nPaper orientation: ")) { AllowNone = true };
            AddRussianKeyword(orientation.Keywords, "Landscape", "Альбомная");
            AddRussianKeyword(orientation.Keywords, "Portrait", "Книжная");
            orientation.Keywords.Default = format == "A4" ? "Portrait" : "Landscape";
            var orientationResult = editor.GetKeywords(orientation);
            if (orientationResult.Status != PromptStatus.OK && orientationResult.Status != PromptStatus.None) return false;
            bool landscape = KeywordName(orientationResult, format == "A4" ? "Portrait" : "Landscape") == "Landscape";

            var validator = PlotSettingsValidator.Current;
            validator.RefreshLists(settings);
            var devices = validator.GetPlotDeviceList();
            foreach (var device in new[] { "DWG To PDF.pc3", "AutoCAD PDF (General Documentation).pc3" })
            {
                if (!devices.Contains(device)) continue;
                validator.SetPlotConfigurationName(settings, device, null);
                validator.RefreshLists(settings);
                var media = validator.GetCanonicalMediaNameList(settings).Cast<string>()
                    .FirstOrDefault(name => Regex.IsMatch(name, $@"^ISO_full_bleed_{format}_", RegexOptions.IgnoreCase));
                if (media == null) continue;
                validator.SetCanonicalMediaName(settings, media);
                validator.SetPlotPaperUnits(settings, PlotPaperUnit.Millimeters);
                var size = settings.PlotPaperSize;
                bool rotate = (size.X > size.Y) != landscape;
                validator.SetPlotRotation(settings, rotate ? PlotRotation.Degrees090 : PlotRotation.Degrees000);
                sheet = rotate ? new SheetSize(size.Y, size.X) : new SheetSize(size.X, size.Y);
                validator.SetPlotType(settings, PlotType.Layout);
                validator.SetUseStandardScale(settings, true);
                validator.SetStdScaleType(settings, StdScaleType.StdScale1To1);
                validator.SetPlotOrigin(settings, Point2d.Origin);
                validator.SetZoomToPaperOnUpdate(settings, true);
                return true;
            }
            editor.WriteMessage(Ui.Text($"\nВ профиле AutoCAD недоступен формат ISO {format} без полей для PDF.",
                $"\nFull-bleed ISO {format} PDF media is unavailable in this AutoCAD profile."));
            return false;
        }

        private static void SaveSheetSize(Layout layout, Transaction tr, SheetSize sheet)
        {
            if (layout.ExtensionDictionary.IsNull) layout.CreateExtensionDictionary();
            var dictionary = (DBDictionary)tr.GetObject(layout.ExtensionDictionary, OpenMode.ForWrite);
            using var data = new ResultBuffer(new TypedValue((int)DxfCode.Real, sheet.Width),
                new TypedValue((int)DxfCode.Real, sheet.Height));
            using var record = new Xrecord { Data = data };
            dictionary.SetAt(SheetKey, record);
            tr.AddNewlyCreatedDBObject(record, true);
        }

        private static bool TryReadSheetSize(Database db, ObjectId layoutId, out SheetSize sheet)
        {
            sheet = default;
            using var tr = db.TransactionManager.StartOpenCloseTransaction();
            var layout = (Layout)tr.GetObject(layoutId, OpenMode.ForRead);
            if (layout.ExtensionDictionary.IsNull) return false;
            var dictionary = (DBDictionary)tr.GetObject(layout.ExtensionDictionary, OpenMode.ForRead);
            if (!dictionary.Contains(SheetKey)) return false;
            var record = (Xrecord)tr.GetObject(dictionary.GetAt(SheetKey), OpenMode.ForRead);
            using var data = record.Data;
            if (data?.AsArray() is not TypedValue[] { Length: 2 } values ||
                values[0].Value is not double width || values[1].Value is not double height) return false;
            sheet = new SheetSize(width, height);
            return width > 0 && height > 0;
        }

        private static void AddSheetFrame(Database db, Transaction tr, BlockTableRecord space, SheetSize sheet)
        {
            var corners = new[]
            {
                new Point2d(BindingMargin, SheetMargin), new Point2d(sheet.Width - SheetMargin, SheetMargin),
                new Point2d(sheet.Width - SheetMargin, sheet.Height - SheetMargin), new Point2d(BindingMargin, sheet.Height - SheetMargin)
            };
            using var border = PlanPolyline(corners, true);
            border.SetDatabaseDefaults(db);
            border.LayerId = GetLayer(db, tr, "MC-SHEET-FRAME", 7);
            border.LineWeight = LineWeight.LineWeight050;
            AppendDraftEntity(space, tr, border);
        }

        private static void AddSheetViewTitle(Database db, Transaction tr, BlockTableRecord space,
            Point2d lowerLeft, double width, string title, int denominator)
        {
            using var text = new DBText();
            text.SetDatabaseDefaults(db);
            text.LayerId = GetLayer(db, tr, AnnotationLayer, 7);
            text.TextStyleId = DraftTextStyle(db, tr);
            text.Height = 5.25;
            text.HorizontalMode = TextHorizontalMode.TextCenter;
            text.AlignmentPoint = new Point3d(lowerLeft.X + width / 2, lowerLeft.Y + 1, 0);
            text.TextString = title.Length == 0 ? $"1:{denominator}" : $"{title} (1:{denominator})";
            AppendDraftEntity(space, tr, text);
        }
    }
}
