using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string DraftZeroKey = "MOONCAD_DRAFT_ZERO";
        private const string LinkedLevelKey = "MOONCAD_LINKED_LEVEL";

        private sealed record DraftZero(Point3d ReferencedPoint, Point3d Shelf, double UnitsPerPaper, ObjectId[] Graphics);

        [CommandMethod("FPSPDSZERO")]
        public void SetSpdsZeroLevel()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            var db = doc.Database;
            var previous = ReadDraftZero(db);
            DraftZero next;
            if (previous == null)
            {
                if (DraftScaleForDimensions(editor, db) is not DraftScale scale) return;
                next = PickDraftZero(editor, scale.UnitsPerPaper, null);
            }
            else
            {
                var options = new PromptKeywordOptions(Ui.Text("\nЧто изменить в отметке 0,000: ", "\nWhat should change on the zero datum: "))
                    { AllowNone = true };
                AddRussianKeyword(options.Keywords, "Level", "Уровень");
                AddRussianKeyword(options.Keywords, "Label", "Полка");
                options.Keywords.Default = "Level";
                var choice = editor.GetKeywords(options);
                if (choice.Status != PromptStatus.OK && choice.Status != PromptStatus.None) return;
                next = KeywordName(choice, "Level") == "Label"
                    ? MoveDatumShelf(editor, previous) : PickDraftZero(editor, previous.UnitsPerPaper, previous);
            }
            if (next == null) return;

            using var tr = db.TransactionManager.StartTransaction();
            var space = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
            var layer = GetLayer(db, tr, AnnotationLayer, 7);
            var style = DraftTextStyle(db, tr);
            ReplaceDraftZero(db, tr, space, layer, style, next);
            int updated = previous != null && previous.ReferencedPoint.Y != next.ReferencedPoint.Y
                ? UpdateLinkedLevels(tr, space, next.ReferencedPoint.Y) : 0;
            tr.Commit();
            editor.WriteMessage(Ui.Text(
                $"\nОтметка 0,000 сохранена. Пересчитано связанных отметок: {updated}.",
                $"\nZero datum saved. Linked level marks recalculated: {updated}."));
        }

        private static DraftZero PickDraftZero(Editor editor, double unitsPerPaper, DraftZero previous)
        {
            var result = editor.GetPoint(Ui.Text("\nУкажи на фасаде точку уровня 0,000: ", "\nPick the 0.000 reference point on the elevation: "));
            if (result.Status != PromptStatus.OK) return null;
            var point = DraftPoint(result.Value);
            using var markers = new PickMarkers();
            markers.Add(editor, point, true);
            var shelf = editor.GetPoint(new PromptPointOptions(Ui.Text(
                "\nМесто полки нулевой отметки. Enter оставляет предложенное место: ",
                "\nPick the zero datum label location or press Enter for the suggested position: "))
                { AllowNone = true, BasePoint = point, UseBasePoint = true });
            if (shelf.Status != PromptStatus.OK && shelf.Status != PromptStatus.None) return null;
            var suggested = previous == null ? point + new Vector3d(8 * unitsPerPaper, 6 * unitsPerPaper, 0)
                : previous.Shelf + (point - previous.ReferencedPoint);
            var label = shelf.Status == PromptStatus.OK ? DraftPoint(shelf.Value) : suggested;
            return new DraftZero(point, label, unitsPerPaper, previous?.Graphics ?? Array.Empty<ObjectId>());
        }

        private static DraftZero MoveDatumShelf(Editor editor, DraftZero previous)
        {
            using var markers = new PickMarkers();
            markers.Add(editor, previous.ReferencedPoint, true);
            var result = editor.GetPoint(new PromptPointOptions(Ui.Text(
                "\nНовое место полки отметки 0,000: ", "\nPick a new location for the zero datum label: "))
                { BasePoint = previous.ReferencedPoint, UseBasePoint = true });
            return result.Status == PromptStatus.OK ? previous with { Shelf = DraftPoint(result.Value) } : null;
        }

        [CommandMethod("FPSPDSLEVEL")]
        public void AddSpdsLevels()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            var db = doc.Database;
            if (!InProjectionView(editor) || DraftScaleForDimensions(editor, db) is not DraftScale scale) return;
            var zero = ReadDraftZero(db);
            bool newZero = zero == null;
            zero ??= PickDraftZero(editor, scale.UnitsPerPaper, null);
            if (zero == null) return;

            var levels = new List<(Point3d Measured, Point3d Label)>();
            using var markers = new PickMarkers();
            while (true)
            {
                var measured = editor.GetPoint(new PromptPointOptions(Ui.Text(
                    "\nТочка уровня на фасаде. Enter — сохранить отметки: ", "\nPick an elevation point. Enter saves the level marks: "))
                    { AllowNone = levels.Count > 0 });
                if (measured.Status == PromptStatus.None) break;
                if (measured.Status != PromptStatus.OK) return;
                var point = DraftPoint(measured.Value);
                markers.Add(editor, point);
                var label = editor.GetPoint(Ui.Text("\nПоложение полки отметки: ", "\nPosition of the level-mark shelf: "));
                if (label.Status != PromptStatus.OK) return;
                levels.Add((point, DraftPoint(label.Value)));
            }

            markers.Dispose();
            using var tr = db.TransactionManager.StartTransaction();
            var space = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
            var layer = GetLayer(db, tr, AnnotationLayer, 7);
            var style = DraftTextStyle(db, tr);
            if (newZero) ReplaceDraftZero(db, tr, space, layer, style, zero);
            foreach (var (measured, label) in levels)
            {
                double metersPerUnit = scale.MillimetersPerUnit / 1000;
                double height = (measured.Y - zero.ReferencedPoint.Y) * metersPerUnit;
                DrawLevelMark(db, tr, space, layer, style, measured, label, scale.UnitsPerPaper, FormatElevation(height),
                    metersPerUnit);
            }
            tr.Commit();
        }

        private static DraftZero ReadDraftZero(Database db)
        {
            using var tr = db.TransactionManager.StartOpenCloseTransaction();
            var stored = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (!stored.Contains(DraftZeroKey)) return null;
            var record = (Xrecord)tr.GetObject(stored.GetAt(DraftZeroKey), OpenMode.ForRead);
            using var data = record.Data;
            if (data?.AsArray() is not TypedValue[] { Length: >= 3 } values || values[0].Value is not Point3d point ||
                values[1].Value is not Point3d shelf || values[2].Value is not double width || !double.IsFinite(width) || width <= 0)
                return null;
            return new DraftZero(point, shelf, width, values.Skip(3).Select(value => value.Value).OfType<ObjectId>().ToArray());
        }

        private static void ReplaceDraftZero(Database db, Transaction tr, BlockTableRecord space, ObjectId layer,
            ObjectId style, DraftZero datum)
        {
            foreach (var id in datum.Graphics)
                if (Exists(id)) tr.GetObject(id, OpenMode.ForWrite, false, true).Erase();
            var graphics = DrawLevelMark(db, tr, space, layer, style, datum.ReferencedPoint, datum.Shelf,
                datum.UnitsPerPaper, FormatElevation(0));
            var values = new List<TypedValue>
            {
                new((int)DxfCode.XCoordinate, datum.ReferencedPoint),
                new((int)DxfCode.XCoordinate, datum.Shelf),
                new((int)DxfCode.Real, datum.UnitsPerPaper)
            };
            foreach (var id in graphics) values.Add(new TypedValue((int)DxfCode.SoftPointerId, id));
            var stored = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            using var data = new ResultBuffer(values.ToArray());
            if (stored.Contains(DraftZeroKey))
            {
                var record = (Xrecord)tr.GetObject(stored.GetAt(DraftZeroKey), OpenMode.ForWrite);
                record.Data = data;
                return;
            }
            using var created = new Xrecord { Data = data, XlateReferences = true };
            stored.SetAt(DraftZeroKey, created);
            tr.AddNewlyCreatedDBObject(created, true);
        }

        private static int UpdateLinkedLevels(Transaction tr, BlockTableRecord space, double zeroY)
        {
            int updated = 0;
            foreach (ObjectId id in space)
            {
                if (!Exists(id) || id.ObjectClass.DxfName != "TEXT") continue;
                var text = (DBText)tr.GetObject(id, OpenMode.ForRead);
                if (text.ExtensionDictionary.IsNull) continue;
                var stored = (DBDictionary)tr.GetObject(text.ExtensionDictionary, OpenMode.ForRead);
                if (!stored.Contains(LinkedLevelKey)) continue;
                var record = (Xrecord)tr.GetObject(stored.GetAt(LinkedLevelKey), OpenMode.ForRead);
                using var data = record.Data;
                if (data?.AsArray() is not TypedValue[] { Length: 2 } values ||
                    values[0].Value is not double y || values[1].Value is not double metersPerUnit) continue;
                var editable = (DBText)tr.GetObject(id, OpenMode.ForWrite, false, true);
                editable.TextString = FormatElevation((y - zeroY) * metersPerUnit);
                updated++;
            }
            return updated;
        }

        private static List<ObjectId> DrawLevelMark(Database db, Transaction tr, BlockTableRecord space, ObjectId layer,
            ObjectId style, Point3d measured, Point3d label, double unit, string text, double? metersPerUnit = null)
        {
            var tip = new Point3d(label.X, measured.Y, 0);
            double side = label.X < measured.X ? -1 : 1;
            var elbow = new Point3d(tip.X, Math.Max(label.Y, tip.Y + 5 * unit), 0);
            var end = elbow + Vector3d.XAxis * (side * 19 * unit);
            double tick = 3 * unit / Math.Sqrt(2);
            var graphics = new List<ObjectId>(6);
            void AddLine(Point3d from, Point3d to)
            {
                if (from.DistanceTo(to) < 1e-8) return;
                using var line = new Line(from, to);
                line.SetDatabaseDefaults(db);
                line.LayerId = layer;
                line.LineWeight = LineWeight.LineWeight018;
                AppendDraftEntity(space, tr, line);
                graphics.Add(line.ObjectId);
            }
            AddLine(measured, tip);
            AddLine(tip, elbow);
            AddLine(tip, tip + new Vector3d(-tick, tick, 0));
            AddLine(tip, tip + new Vector3d(tick, tick, 0));
            AddLine(elbow, end);

            using var note = new DBText();
            note.SetDatabaseDefaults(db);
            note.LayerId = layer;
            note.TextStyleId = style;
            note.Height = DraftTextHeight * unit;
            note.Position = new Point3d(Math.Min(elbow.X, end.X) + unit, elbow.Y + unit, 0);
            note.TextString = text;
            AppendDraftEntity(space, tr, note);
            graphics.Add(note.ObjectId);
            if (metersPerUnit is double factor)
            {
                note.CreateExtensionDictionary();
                var stored = (DBDictionary)tr.GetObject(note.ExtensionDictionary, OpenMode.ForWrite);
                using var data = new ResultBuffer(new TypedValue((int)DxfCode.Real, measured.Y),
                    new TypedValue((int)DxfCode.Real, factor));
                using var record = new Xrecord { Data = data };
                stored.SetAt(LinkedLevelKey, record);
                tr.AddNewlyCreatedDBObject(record, true);
            }
            return graphics;
        }

        private static string FormatElevation(double height)
        {
            double rounded = Math.Round(height, 3, MidpointRounding.AwayFromZero);
            return rounded.ToString("+0.000;-0.000;0.000", CultureInfo.GetCultureInfo("ru-RU"));
        }
    }
}
