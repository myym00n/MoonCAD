using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string CutsKey = "FACADE_PANELS_SECTIONS";
        private const string ActiveCutKey = "FACADE_PANELS_ACTIVE_SECTION";
        private enum CutSide { Level, Top, Bottom, Left, Right, Line, LineBack }
        private sealed record SavedCut(string Key, string Name, ObjectId Cloud, CutSide Side,
            double Center, double Thickness, double Shift, Extents3d? Area = null,
            Point3d LineStart = default, Vector3d LineDirection = default, ObjectId Reference = default)
        {
            public bool IsPlan => Side == CutSide.Top || Side == CutSide.Bottom;
            public bool IsLine => Side == CutSide.Line || Side == CutSide.LineBack;
            public override string ToString() => $"{Name} · {Side switch
            {
                CutSide.Level => Ui.Text("уровень", "level"),
                CutSide.Top => Ui.Text("сверху", "top"),
                CutSide.Bottom => Ui.Text("снизу", "bottom"),
                CutSide.Left => Ui.Text("слева", "left"),
                CutSide.Line => Ui.Text("по линии", "along line"),
                CutSide.LineBack => Ui.Text("по линии сзади", "along line from back"),
                _ => Ui.Text("справа", "right")
            }}";
        }

        [CommandMethod("FPCUT")]
        public void ManageSavedCuts()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (!InModel(doc.Editor)) return;
            var editor = doc.Editor;
            var options = new PromptKeywordOptions(Ui.Text("\nМенеджер сечений: ", "\nSection manager: "));
            AddRussianKeyword(options.Keywords, "List", "Список");
            AddRussianKeyword(options.Keywords, "Open", "Открыть");
            AddRussianKeyword(options.Keywords, "Preview", "Предпросмотр");
            AddRussianKeyword(options.Keywords, "Show", "Показать");
            AddRussianKeyword(options.Keywords, "Hide", "Скрыть");
            AddRussianKeyword(options.Keywords, "Delete", "Удалить");
            AddRussianKeyword(options.Keywords, "Anchor", "Привязать");
            AddRussianKeyword(options.Keywords, "Rename", "Переименовать");
            AddRussianKeyword(options.Keywords, "Move", "Сдвинуть");
            AddRussianKeyword(options.Keywords, "Center", "Положение");
            AddRussianKeyword(options.Keywords, "Thickness", "Толщина");
            options.Keywords.Default = "List";
            var chosen = editor.GetKeywords(options);
            if (chosen.Status != PromptStatus.OK && chosen.Status != PromptStatus.None) return;
            var cuts = ReadCuts(doc.Database);
            if (cuts.Count == 0)
            {
                editor.WriteMessage(Ui.Text("\nСписок пуст. Создай сечение через кнопку «Сечение в области».", "\nThe list is empty. Create a section with Section in area."));
                return;
            }
            string action = KeywordName(chosen, "List");
            if (action == "List")
            {
                for (int i = 0; i < cuts.Count; i++)
                    editor.WriteMessage($"\n{i + 1}. {cuts[i]}");
                return;
            }
            var entry = editor.GetString(Ui.Text("\nНомер из списка сечений или ключ: ", "\nSection number from the list, or its key: "));
            if (entry.Status != PromptStatus.OK) return;
            var cut = int.TryParse(entry.StringResult, out int index) && index >= 1 && index <= cuts.Count
                ? cuts[index - 1]
                : cuts.Find(item => item.Key.Equals(entry.StringResult, StringComparison.OrdinalIgnoreCase));
            if (cut == null)
            {
                editor.WriteMessage(Ui.Text("\nСечение не найдено. Открой список командой FPCUT List.", "\nSection not found. Use FPCUT List to open the list."));
                return;
            }
            if (action == "Rename")
            {
                var name = editor.GetString(new PromptStringOptions(Ui.Text("\nНовое имя сечения: ", "\nNew section name: ")) { AllowSpaces = true });
                if (name.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(name.StringResult)) return;
                string label = name.StringResult.Trim();
                if (cuts.Exists(item => item.Key != cut.Key && item.Name.Equals(label, StringComparison.OrdinalIgnoreCase)))
                {
                    editor.WriteMessage(Ui.Text("\nСечение с таким именем уже есть.", "\nA section with that name already exists."));
                    return;
                }
                WriteCut(doc.Database, cut with { Name = label }, false);
                editor.WriteMessage(Ui.Text($"\nИмя сечения: {label}.", $"\nSection name: {label}."));
                return;
            }
            if (action == "Open")
            {
                OpenSavedCut(doc, cut);
                return;
            }
            if (action == "Preview" || action == "Show" || action == "Hide")
            {
                bool show = action == "Show" || (action == "Preview" && !IsWorkingViewShown(doc.Database, cut.Key));
                if (!SetSavedWorkVisibility(doc.Database, cut.Key, show) && show) OpenSavedCut(doc, cut, keepView: true);
                editor.Regen();
                return;
            }
            if (action == "Delete")
            {
                using var tr = doc.Database.TransactionManager.StartTransaction();
                var root = (DBDictionary)tr.GetObject(doc.Database.NamedObjectsDictionaryId, OpenMode.ForWrite);
                MigrateWorkingViews(tr, root);
                var view = ReadWorkingViews(tr, root).Find(item => item.Key == cut.Key);
                if (view != null)
                {
                    SetWorkingVisibility(tr, root, view, false, false);
                    EraseWorkingObjects(tr, view);
                }
                var working = WorkingDictionary(tr, root);
                if (working?.Contains(cut.Key) == true)
                    tr.GetObject(working.GetAt(cut.Key), OpenMode.ForWrite).Erase();
                var cutsDict = (DBDictionary)tr.GetObject(root.GetAt(CutsKey), OpenMode.ForRead);
                tr.GetObject(cutsDict.GetAt(cut.Key), OpenMode.ForWrite).Erase();
                tr.Commit();
                editor.Regen();
                return;
            }
            if (action == "Anchor")
            {
                if (cut.Side == CutSide.Level || (cut.IsLine && !SectionLineAxis(cut.LineDirection).HasValue))
                {
                    editor.WriteMessage(Ui.Text("\nДля привязки выбери горизонтальное или вертикальное сечение фасада.", "\nSelect a horizontal or vertical façade section to align it."));
                    return;
                }
                var front = PickFrontView(doc);
                if (!front.IsNull) OpenSavedCut(doc, cut with { Reference = front, Shift = 0 });
                return;
            }

            var value = PromptSliceNumber(editor, action switch
            {
                "Move" => Ui.Text("\nСдвиг центра со знаком в единицах DWG: ", "\nSigned change in center position in drawing units: "),
                "Center" when cut.IsLine => Ui.Text("\nСмещение центра от секущей линии в единицах DWG: ", "\nCenter offset from the cutting line in drawing units: "),
                "Center" => Ui.Text("\nНовое положение центра в единицах DWG: ", "\nNew center position in drawing units: "),
                _ => Ui.Text("\nНовая полная толщина в единицах DWG: ", "\nNew full thickness in drawing units: ")
            }, action == "Move" ? 0 : action == "Center" ? cut.Center : cut.Thickness, action == "Thickness");
            if (!value.HasValue) return;
            var edited = action switch
            {
                "Move" => cut with { Center = cut.Center + value.Value },
                "Center" => cut with { Center = value.Value },
                _ => cut with { Thickness = value.Value }
            };
            if (!IsFiniteNumber(edited.Center))
            {
                editor.WriteMessage(Ui.Text("\nПоложение центра выходит за допустимые числовые пределы.", "\nThe center position is outside the allowed numeric range."));
                return;
            }
            bool keepView = string.Equals(ActiveSavedCut(doc.Database), cut.Key, StringComparison.OrdinalIgnoreCase);
            if (edited != cut || !keepView) OpenSavedCut(doc, edited, keepView);
        }

        private static void OpenSavedCut(Document doc, SavedCut cut, bool keepView = false)
        {
            if (!Exists(cut.Cloud))
            {
                doc.Editor.WriteMessage(Ui.Text("\nОблако этого сечения удалено из DWG.", "\nThis section's point cloud was deleted from the DWG."));
                return;
            }
            var editor = doc.Editor;
            using var previousView = editor.GetCurrentView();
            var previousUcs = editor.CurrentUserCoordinateSystem;
            var follow = Acad.GetSystemVariable("UCSFOLLOW");
            bool shown = false;
            try
            {
                Acad.SetSystemVariable("UCSFOLLOW", 0);
                editor.SetImpliedSelection(Array.Empty<ObjectId>());
                if (cut.Side == CutSide.Level)
                {
                    var area = ReadInteriorSliceRange(doc.Database, cut.Cloud, cut.Area);
                    if (area == null) return;
                    area.Height = cut.Center;
                    area.Thickness = cut.Thickness;
                    shown = ApplyInteriorSlice(doc, cut.Cloud, area, cut.Key, keepView);
                }
                else shown = cut.IsLine ? ShowLineCut(doc, cut, keepView) : ShowFacadeCut(doc, cut, keepView);
            }
            finally
            {
                if (keepView || !shown)
                {
                    editor.CurrentUserCoordinateSystem = previousUcs;
                    editor.SetCurrentView(previousView);
                    editor.Regen();
                }
                Acad.SetSystemVariable("UCSFOLLOW", follow);
            }
            if (shown) WriteCut(doc.Database, cut, true);
        }

        private static bool ShowFacadeCut(Document doc, SavedCut cut, bool keepView = false)
        {
            var bounds = cut.Area ?? SectionCloudBounds(doc.Database, cut.Cloud);
            var band = SectionBand(doc.Editor, cut.Center, cut.Thickness,
                cut.IsPlan ? bounds.MinPoint.Y : bounds.MinPoint.X, cut.IsPlan ? bounds.MaxPoint.Y : bounds.MaxPoint.X);
            if (!band.HasValue)
                return false;
            var (low, high) = band.Value;
            var reference = AlignSection(doc.Database, cut.Cloud, cut.Reference);
            var (crop, transform) = SectionGeometry(bounds, cut.Side, low, high, reference);
            double pad = Math.Max(bounds.MaxPoint.X - bounds.MinPoint.X, bounds.MaxPoint.Y - bounds.MinPoint.Y) * 0.1;
            doc.Editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
            doc.Editor.Command("_.PLAN", "_World");
            ZoomWindow(doc.Editor, bounds.MinPoint.X - pad, bounds.MinPoint.Y - pad,
                bounds.MaxPoint.X + pad, bounds.MaxPoint.Y + pad);
            string layer = cut.IsPlan ? TopLayer : cut.Side == CutSide.Left ? LeftLayer : SideLayer;
            var limits = SectionAreaGuides(cut.Area);
            limits.Add(SectionLimit(bounds, cut.IsPlan, low));
            limits.Add(SectionLimit(bounds, cut.IsPlan, high));
            var frontView = bounds;
            if (reference != null) frontView.TransformBy(Matrix3d.Displacement(reference.ToFront));
            bool shown = ShowWorkingProjection(doc, cut.Cloud, ObjectId.Null, frontView, crop, transform, cut.IsPlan,
                cut.Shift, reference?.Bounds ?? bounds, !cut.Area.HasValue, limits, layer, keepView, sectionKey: cut.Key);
            if (shown && reference != null)
                doc.Editor.WriteMessage(cut.IsPlan ? Ui.Text("\nСечение сохраняет X основного фасада.", "\nThe section keeps the main façade's X coordinate.")
                    : Ui.Text("\nСечение сохраняет высоты Y основного фасада.", "\nThe section keeps the main façade's Y elevation."));
            return shown;
        }

        private static (double Low, double High)? SectionBand(Editor editor, double center, double thickness,
            double minimum, double maximum)
        {
            double low = center - thickness / 2;
            double high = center + thickness / 2;
            if (!IsFiniteNumber(low) || !IsFiniteNumber(high) || thickness < 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nУкажи допустимые координаты и положительную толщину сечения.", "\nEnter valid coordinates and a positive section thickness."));
                return null;
            }
            double visibleLow = Math.Max(low, minimum);
            double visibleHigh = Math.Min(high, maximum);
            if (visibleHigh - visibleLow < 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nПолоса сечения не пересекает облако. Прежнее сечение сохранено.", "\nThe section band does not intersect the cloud. The previous section was kept."));
                return null;
            }
            return (visibleLow, visibleHigh);
        }

        private static string NewCutKey() => "S" + Guid.NewGuid().ToString("N");

        private static SavedCut FindLevelCut(Database db, ObjectId source, double center, double thickness, Extents3d area) =>
            ReadCuts(db).Find(item =>
                item.Cloud == source && item.Side == CutSide.Level && item.Center == center &&
                item.Thickness == thickness && item.Area.HasValue &&
                item.Area.Value.MinPoint.IsEqualTo(area.MinPoint) && item.Area.Value.MaxPoint.IsEqualTo(area.MaxPoint));

        private static void SaveNewCut(Document doc, SavedCut cut)
        {
            var names = new HashSet<string>(ReadCuts(doc.Database).Select(item => item.Name), StringComparer.OrdinalIgnoreCase);
            string prefix = cut.Side == CutSide.Level ? Ui.Text("Срез", "Slice") : Ui.Text("Сечение", "Section");
            int number = 1;
            while (names.Contains($"{prefix} {number}")) number++;
            var named = cut with { Name = $"{prefix} {number}" };
            WriteCut(doc.Database, named, true);
            doc.Editor.WriteMessage(Ui.Text($"\nСохранено в списке сечений: {named.Name}.", $"\nSaved in the section list: {named.Name}."));
        }

        private static List<SavedCut> ReadCuts(Database db)
        {
            var cuts = new List<SavedCut>();
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var root = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                if (root.Contains(CutsKey))
                    foreach (DBDictionaryEntry item in (DBDictionary)tr.GetObject(root.GetAt(CutsKey), OpenMode.ForRead))
                        using (var data = ((Xrecord)tr.GetObject(item.Value, OpenMode.ForRead)).Data)
                        {
                            var values = data.AsArray();
                            Extents3d? area = values.Length >= 12
                                ? new Extents3d(CutPoint(values, 6), CutPoint(values, 9)) : null;
                            cuts.Add(new SavedCut(item.Key, (string)values[0].Value, (ObjectId)values[1].Value,
                                (CutSide)(short)values[2].Value, (double)values[3].Value, (double)values[4].Value,
                                (double)values[5].Value, area, values.Length >= 18 ? CutPoint(values, 12) : default,
                                values.Length >= 18 ? CutPoint(values, 15) - Point3d.Origin : default,
                                values[values.Length - 1].Value is ObjectId id ? id : ObjectId.Null));
                        }
            }
            return cuts.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static Point3d CutPoint(TypedValue[] values, int index) =>
            new Point3d((double)values[index].Value, (double)values[index + 1].Value, (double)values[index + 2].Value);

        private static string ActiveSavedCut(Database db)
        {
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var root = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                string key = LastWorkingView(tr, root);
                if (key.StartsWith("S", StringComparison.Ordinal) &&
                    ReadWorkingViews(tr, root).Exists(view => view.Key == key && IsUnfoldVisible(tr, view.Preview)))
                    return key;
                if (!root.Contains(FocusKey) || !root.Contains(ActiveCutKey)) return null;
                using var section = ((Xrecord)tr.GetObject(root.GetAt(ActiveCutKey), OpenMode.ForRead)).Data;
                using var focus = ((Xrecord)tr.GetObject(root.GetAt(FocusKey), OpenMode.ForRead)).Data;
                var values = section.AsArray();
                return Equals(values[1].Value, focus.AsArray()[1].Value) && Exists((ObjectId)values[1].Value)
                    ? (string)values[0].Value : null;
            }
        }

        private static SavedCut VisibleLevelCut(Database db)
        {
            var cuts = ReadCuts(db);
            var active = ActiveSavedCut(db);
            using var tr = db.TransactionManager.StartOpenCloseTransaction();
            var root = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            var views = new HashSet<string>(ReadWorkingViews(tr, root)
                .Where(view => IsUnfoldVisible(tr, view.Preview)).Select(view => view.Key), StringComparer.OrdinalIgnoreCase);
            return cuts.Find(cut => cut.Side == CutSide.Level && cut.Key == active && Exists(cut.Cloud)) ??
                cuts.LastOrDefault(cut => cut.Side == CutSide.Level && views.Contains(cut.Key) && Exists(cut.Cloud));
        }

        private static void WriteCut(Database db, SavedCut cut, bool active)
        {
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var root = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                DBDictionary cuts;
                if (root.Contains(CutsKey))
                    cuts = (DBDictionary)tr.GetObject(root.GetAt(CutsKey), OpenMode.ForWrite);
                else
                {
                    root.UpgradeOpen();
                    cuts = new DBDictionary();
                    root.SetAt(CutsKey, cuts);
                    tr.AddNewlyCreatedDBObject(cuts, true);
                }
                var fields = new List<TypedValue>
                {
                    new TypedValue((int)DxfCode.Text, cut.Name),
                    new TypedValue((int)DxfCode.SoftPointerId, cut.Cloud), new TypedValue((int)DxfCode.Int16, (short)cut.Side),
                    new TypedValue((int)DxfCode.Real, cut.Center), new TypedValue((int)DxfCode.Real, cut.Thickness),
                    new TypedValue((int)DxfCode.Real, cut.Shift)
                };
                void AddPoint(Point3d point)
                {
                    fields.Add(new TypedValue((int)DxfCode.Real, point.X));
                    fields.Add(new TypedValue((int)DxfCode.Real, point.Y));
                    fields.Add(new TypedValue((int)DxfCode.Real, point.Z));
                }
                if (cut.Area.HasValue)
                {
                    AddPoint(cut.Area.Value.MinPoint);
                    AddPoint(cut.Area.Value.MaxPoint);
                }
                if (cut.IsLine)
                {
                    AddPoint(cut.LineStart);
                    AddPoint(Point3d.Origin + cut.LineDirection);
                }
                if (Exists(cut.Reference)) fields.Add(new TypedValue((int)DxfCode.SoftPointerId, cut.Reference));
                SetCutRecord(tr, cuts, cut.Key, fields.ToArray());
                if (active && Exists(cut.Reference) && cut.Reference != cut.Cloud)
                    RememberSectionCopy(tr, (PointCloudEx)tr.GetObject(cut.Cloud, OpenMode.ForWrite, false, true), cut.Reference);
                tr.Commit();
            }
        }

        private static void SetCutRecord(Transaction tr, DBDictionary dict, string key, params TypedValue[] values)
        {
            if (!dict.Contains(key)) AddRecord(tr, dict, key, values);
            else
            {
                using var data = new ResultBuffer(values);
                ((Xrecord)tr.GetObject(dict.GetAt(key), OpenMode.ForWrite)).Data = data;
            }
        }
    }
}
