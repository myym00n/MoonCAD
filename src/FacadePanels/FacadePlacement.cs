using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        [CommandMethod("FPDATUM", CommandFlags.UsePickSet)]
        public void SetDatumFromLine()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (!InModel(doc.Editor)) return;
            var selection = doc.Editor.SelectImplied();
            ObjectId picked = ObjectId.Null;
            if (selection.Status == PromptStatus.OK && selection.Value.Count == 1 &&
                selection.Value[0].ObjectId.ObjectClass.DxfName == "LINE")
            {
                picked = selection.Value[0].ObjectId;
                doc.Editor.SetImpliedSelection(Array.Empty<ObjectId>());
            }
            var datum = PickDatum(doc, picked);
            if (!datum.HasValue) return;
            var (height, segment) = datum.Value;

            var db = doc.Database;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
                // Before the first layout the position of the red line is still unset.
                double? lineY = null;
                if (dict.Contains(DatumKey))
                {
                    using (var data = ((Xrecord)tr.GetObject(dict.GetAt(DatumKey), OpenMode.ForRead)).Data)
                    {
                        TypedValue[] values = data.AsArray();
                        if (values.Length > 1)
                        {
                            double shift = height - (double)values[0].Value;
                            lineY = (double)values[1].Value + shift;
                            var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForRead);
                            foreach (ObjectId id in model)
                            {
                                if (id.ObjectClass.DxfName != "LINE") continue;
                                var line = (Line)tr.GetObject(id, OpenMode.ForRead);
                                if (line.Layer != DatumLayer) continue;
                                line = (Line)tr.GetObject(id, OpenMode.ForWrite, false, true);
                                line.TransformBy(Matrix3d.Displacement(new Vector3d(0, shift, 0)));
                            }
                        }
                    }
                }
                if (segment.HasValue) WriteDatumSegment(db, tr, segment.Value);
                WriteDatum(tr, dict, height, lineY);
                tr.Commit();
            }
            doc.Editor.Regen();
            doc.Editor.WriteMessage(Ui.Text($"\nОбщая отметка МСК: {height:G12}.", $"\nShared WCS elevation: {height:G12}."));
        }

        private static (double Height, (Point3d Start, Point3d End)? Segment)? PickDatum(
            Document doc, ObjectId picked = default, bool allowHeight = false)
        {
            var editor = doc.Editor;
            var mode = new PromptKeywordOptions(Ui.Text("\nКак задать общую отметку: ", "\nHow should the shared datum be set: "));
            AddRussianKeyword(mode.Keywords, "Draw", "Начертить");
            AddRussianKeyword(mode.Keywords, "Select", "Выбрать");
            if (allowHeight) AddRussianKeyword(mode.Keywords, "Height", "Высота");
            mode.Keywords.Default = "Draw";
            var select = new PromptEntityOptions(Ui.Text("\nЩёлкни по готовому горизонтальному отрезку у исходного облака: ", "\nSelect an existing horizontal line near the source cloud: "));
            select.SetRejectMessage(Ui.Text("\nНужен объект «Отрезок».", "\nSelect a Line entity."));
            select.AddAllowedClass(typeof(Line), true);
            while (true)
            {
                ObjectId lineId = picked;
                picked = ObjectId.Null;
                if (lineId.IsNull)
                {
                    var choice = editor.GetKeywords(mode);
                    if (choice.Status != PromptStatus.OK && choice.Status != PromptStatus.None) return null;
                    string action = KeywordName(choice, "Draw");
                    if (action == "Height")
                    {
                        var height = editor.GetDouble(Ui.Text("\nВведи высоту Z красной линии в единицах DWG: ", "\nEnter the Z elevation of the red line in drawing units: "));
                        return height.Status == PromptStatus.OK ? (height.Value, null) : null;
                    }
                    if (action == "Draw")
                    {
                        var segment = DrawDatumSegment(editor);
                        return segment.HasValue ? (segment.Value.Start.Z, segment) : null;
                    }
                    var selection = editor.GetEntity(select);
                    if (selection.Status != PromptStatus.OK) return null;
                    lineId = selection.ObjectId;
                }
                using (var tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
                {
                    var line = (Line)tr.GetObject(lineId, OpenMode.ForRead);
                    if (line.Layer != DatumLayer && Math.Abs(line.StartPoint.Z - line.EndPoint.Z) <=
                        Math.Max(1e-8, line.Length * 1e-7))
                        return ((line.StartPoint.Z + line.EndPoint.Z) / 2, null);
                }
                editor.WriteMessage(Ui.Text("\nВыбери горизонтальный отрезок у исходного облака, например по порогу.", "\nSelect a horizontal line near the source cloud, for example at a threshold."));
            }
        }

        private static (Point3d Start, Point3d End)? DrawDatumSegment(Editor editor)
        {
            Matrix3d ucs = editor.CurrentUserCoordinateSystem;
            bool upright = Math.Abs(ucs.CoordinateSystem3d.Yaxis.DotProduct(Vector3d.ZAxis)) >= 0.999999;
            var first = editor.GetPoint(Ui.Text("\nНачало отрезка. Этот клик задаёт высоту отметки: ", "\nStart of line. This point sets the datum elevation: "));
            if (first.Status != PromptStatus.OK) return null;
            var start = first.Value.TransformBy(ucs);
            while (true)
            {
                var second = editor.GetPoint(new PromptPointOptions(Ui.Text("\nКонец отрезка. Укажи длину горизонтали: ", "\nEnd of line. Pick a point to set the length: "))
                {
                    BasePoint = first.Value,
                    UseBasePoint = true
                });
                if (second.Status != PromptStatus.OK) return null;
                var localEnd = upright ? new Point3d(second.Value.X, first.Value.Y, first.Value.Z) : second.Value;
                var worldEnd = localEnd.TransformBy(ucs);
                var end = new Point3d(worldEnd.X, worldEnd.Y, start.Z);
                if (start.DistanceTo(end) > 1e-8) return (start, end);
                editor.WriteMessage(Ui.Text("\nУкажи другой конец, чтобы горизонтальный отрезок имел длину.", "\nPick a different endpoint so the line has nonzero length."));
            }
        }

        private static void WriteDatumSegment(Database db, Transaction tr, (Point3d Start, Point3d End) segment)
        {
            var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
            using (var line = new Line(segment.Start, segment.End) { LayerId = GetLayer(db, tr, "FP-Линия отметки", 1) })
            {
                model.AppendEntity(line);
                tr.AddNewlyCreatedDBObject(line, true);
            }
        }

        private static void WriteDatum(Transaction tr, DBDictionary dict, double height, double? lineY)
        {
            var level = new TypedValue((int)DxfCode.Real, height);
            using (var data = lineY.HasValue
                ? new ResultBuffer(level, new TypedValue((int)DxfCode.Real, lineY.Value))
                : new ResultBuffer(level))
            {
                if (dict.Contains(DatumKey))
                    ((Xrecord)tr.GetObject(dict.GetAt(DatumKey), OpenMode.ForWrite)).Data = data;
                else
                {
                    using (var record = new Xrecord { Data = data })
                    {
                        dict.SetAt(DatumKey, record);
                        tr.AddNewlyCreatedDBObject(record, true);
                    }
                }
            }
        }

        private static double? PickLayoutPosition(Editor editor, Extents3d local, double suggestedX,
            double lineY, double originY, double topY, double gap, bool left, bool right)
        {
            double width = local.MaxPoint.X - local.MinPoint.X;
            double depth = local.MaxPoint.Z - local.MinPoint.Z;
            double bottom = originY + local.MinPoint.Y;
            double frontTop = originY + local.MaxPoint.Y;
            double topBottom = topY - local.MaxPoint.Z;
            double topUpper = topY - local.MinPoint.Z;
            double leftSpan = left ? depth + gap : 0;
            double rightSpan = right ? depth + gap : 0;
            double heightLow = Math.Min(bottom, lineY);
            double heightHigh = Math.Max(topUpper, lineY);
            editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
            editor.Command("_.PLAN", "_World");
            // Start the placement view near the right edge of the last layout.
            ZoomWindow(editor, suggestedX - leftSpan - width * 0.55, heightLow - gap,
                suggestedX + width + rightSpan + gap * 2, heightHigh + gap);

            var manager = TransientManager.CurrentTransientManager;
            var viewports = new IntegerCollection();
            using (var baseline = new Line(new Point3d(suggestedX - 1e6 * gap, lineY, 0),
                new Point3d(suggestedX + 1e6 * gap, lineY, 0)) { ColorIndex = 1 })
            {
                bool showBaseline = manager?.AddTransient(baseline, TransientDrawingMode.DirectTopmost, 128, viewports) == true;
                try
                {
                    while (true)
                    {
                        var answer = editor.GetPoint(Ui.Text("\nКликни место левого края фасада. По высоте он встанет на красную линию: ", "\nClick the position of the façade's left edge. It will align vertically with the red datum line: "));
                        if (answer.Status != PromptStatus.OK) return null;
                        double x = answer.Value.X;
                        var outlines = new List<Line>();
                        AddPreviewRectangle(outlines, x, bottom, x + width, frontTop);
                        AddPreviewRectangle(outlines, x, topBottom, x + width, topUpper);
                        if (left) AddPreviewRectangle(outlines, x - leftSpan, bottom, x - gap, frontTop);
                        if (right) AddPreviewRectangle(outlines, x + width + gap, bottom, x + width + rightSpan, frontTop);

                        using (var selectionView = editor.GetCurrentView())
                        {
                            var shown = new List<Line>();
                            try
                            {
                                ZoomWindow(editor, x - leftSpan - gap, heightLow - gap,
                                    x + width + rightSpan + gap, heightHigh + gap);
                                foreach (var outline in outlines)
                                    if (manager?.AddTransient(outline, TransientDrawingMode.DirectTopmost, 128, viewports) == true)
                                        shown.Add(outline);
                                var confirmation = new PromptKeywordOptions(Ui.Text("\nПодходит место вставки? ", "\nUse this insertion location? "));
                                AddRussianKeyword(confirmation.Keywords, "Accept", "Вставить");
                                AddRussianKeyword(confirmation.Keywords, "Again", "ВыбратьЗаново");
                                confirmation.Keywords.Default = "Accept";
                                var choice = editor.GetKeywords(confirmation);
                                if (choice.Status == PromptStatus.None ||
                                    (choice.Status == PromptStatus.OK && KeywordName(choice) == "Accept")) return x;
                                if (choice.Status != PromptStatus.OK) return null;
                            }
                            finally
                            {
                                foreach (var outline in shown) manager.EraseTransient(outline, viewports);
                                foreach (var outline in outlines) outline.Dispose();
                            }
                            editor.SetCurrentView(selectionView);
                        }
                    }
                }
                finally
                {
                    if (showBaseline) manager.EraseTransient(baseline, viewports);
                }
            }
        }

        private static void AddPreviewRectangle(List<Line> lines, double x0, double y0, double x1, double y1)
        {
            var a = new Point3d(x0, y0, 0);
            var b = new Point3d(x1, y0, 0);
            var c = new Point3d(x1, y1, 0);
            var d = new Point3d(x0, y1, 0);
            lines.Add(new Line(a, b) { ColorIndex = 4 });
            lines.Add(new Line(b, c) { ColorIndex = 4 });
            lines.Add(new Line(c, d) { ColorIndex = 4 });
            lines.Add(new Line(d, a) { ColorIndex = 4 });
        }

        private static void ZoomWindow(Editor editor, double left, double bottom, double right, double top) =>
            editor.Command("_.ZOOM", "_Window", "_non", new Point3d(left, bottom, 0), "_non", new Point3d(right, top, 0));
    }
}
