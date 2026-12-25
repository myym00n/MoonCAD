using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using Polyline = Autodesk.AutoCAD.DatabaseServices.Polyline;

namespace FacadePanels
{
    public partial class Commands
    {
        private sealed record UnfoldSetup(Point3d Placement, double Height,
            (Point3d Start, Point3d End)? DatumSegment, List<ZoneDraft>[] Zones);

        private static void PrepareUnfoldTop(Editor editor)
        {
            using var view = editor.GetCurrentView();
            var wasTop = !view.PerspectiveEnabled &&
                view.ViewDirection.GetNormal().DotProduct(Vector3d.ZAxis) >= 1 - 1e-8;
            editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
            if (!wasTop) editor.Command("_.PLAN", "_World");
        }

        private static UnfoldSetup PickUnfoldSetup(Document doc, Extents3d bounds, List<UnfoldEdge> edges,
            ViewTableRecord previousView, Matrix3d previousUcs)
        {
            var editor = doc.Editor;
            var db = doc.Database;
            var min = bounds.MinPoint;
            var max = bounds.MaxPoint;
            double width = Math.Max(max.X - min.X, max.Y - min.Y);
            var placement = new Point3d(max.X + width * 0.15, min.Y, 0);
            double height = min.Z;
            (Point3d Start, Point3d End)? segment = null;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                if (dict.Contains(DatumKey))
                {
                    using var data = ((Xrecord)tr.GetObject(dict.GetAt(DatumKey), OpenMode.ForRead)).Data;
                    height = (double)data.AsArray()[0].Value;
                }
            }

            var mode = new PromptKeywordOptions(Ui.Text("\nКак задать глубину развёртки: ", "\nHow should the unfolding depth be set: "));
            AddRussianKeyword(mode.Keywords, "Common", "Общая");
            AddRussianKeyword(mode.Keywords, "Manual", "Вручную");
            AddRussianKeyword(mode.Keywords, "Level", "Отметка");
            AddRussianKeyword(mode.Keywords, "Position", "Вставка");
            mode.Keywords.Default = "Common";
            while (true)
            {
                var picked = editor.GetKeywords(mode);
                if (picked.Status != PromptStatus.OK && picked.Status != PromptStatus.None) return null;
                string action = KeywordName(picked, "Common");
                if (action == "Level")
                {
                    editor.CurrentUserCoordinateSystem = previousUcs;
                    editor.SetCurrentView(previousView);
                    var datum = PickDatum(doc, allowHeight: true);
                    if (!datum.HasValue) return null;
                    (height, segment) = datum.Value;
                    PrepareUnfoldTop(editor);
                }
                else if (action == "Position")
                {
                    var location = editor.GetPoint(Ui.Text("\nУкажи левый край развёртки на уровне красной линии: ", "\nPick the left edge of the unfolding at the red datum line: "));
                    if (location.Status != PromptStatus.OK) return null;
                    placement = location.Value;
                }
                else
                {
                    var zones = PickUnfoldDepth(editor, edges, action == "Manual");
                    return zones == null ? null : new UnfoldSetup(placement, height, segment, zones);
                }
            }
        }

        private static (List<UnfoldEdge> Edges, Polyline Draft)? PickUnfoldContour(Document doc, double elevation)
        {
            var editor = doc.Editor;
            var mode = new PromptKeywordOptions(Ui.Text("\nКак задать контур здания в плане: ", "\nHow should the building footprint be defined in plan: "));
            AddRussianKeyword(mode.Keywords, "Draw", "Нарисовать");
            AddRussianKeyword(mode.Keywords, "Select", "Выбрать");
            mode.Keywords.Default = "Draw";
            var answer = editor.GetKeywords(mode);
            if (answer.Status != PromptStatus.OK && answer.Status != PromptStatus.None) return null;
            using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();
            if (KeywordName(answer, "Draw") == "Select")
            {
                var options = new PromptEntityOptions(Ui.Text("\nВыбери готовую полилинию или окружность: ", "\nSelect an existing polyline or circle: "));
                options.SetRejectMessage(Ui.Text("\nНужна полилиния или окружность.", "\nA polyline or circle is required."));
                options.AddAllowedClass(typeof(Polyline), true);
                options.AddAllowedClass(typeof(Polyline3d), true);
                options.AddAllowedClass(typeof(Circle), true);
                var picked = editor.GetEntity(options);
                if (picked.Status != PromptStatus.OK) return null;
                var entity = (Entity)tr.GetObject(picked.ObjectId, OpenMode.ForRead);
                return (UnfoldEdges(tr, entity, picked.PickedPoint, elevation), null);
            }

            List<Point3d> points;
            var ortho = Acad.GetSystemVariable("ORTHOMODE");
            try
            {
                Acad.SetSystemVariable("ORTHOMODE", 0);
                points = PickUnfoldPolygon(editor, Ui.Text("контура", "of the footprint"), elevation);
            }
            finally { Acad.SetSystemVariable("ORTHOMODE", ortho); }
            if (points == null) return null;
            var contour = new Polyline { Closed = true, Elevation = elevation };
            foreach (var point in points)
                contour.AddVertexAt(contour.NumberOfVertices, new Point2d(point.X, point.Y), 0, 0, 0);
            try { return (UnfoldEdges(tr, contour, Point3d.Origin, elevation), contour); }
            catch { contour.Dispose(); throw; }
        }

        private static double PlanDistance(Point3d a, Point3d b) => new Point2d(a.X, a.Y).GetDistanceTo(new Point2d(b.X, b.Y));

        private sealed class UnfoldDraftPreview : IDisposable
        {
            private readonly TransientManager manager = TransientManager.CurrentTransientManager;
            private readonly IntegerCollection viewports = new();
            private readonly List<(Entity Geometry, bool Shown)> graphics = new();

            public void Add(Entity entity)
            {
                bool shown = manager?.AddTransient(entity, TransientDrawingMode.DirectTopmost, 128, viewports) == true;
                graphics.Add((entity, shown));
            }

            public void RemoveLast()
            {
                var (geometry, shown) = graphics[graphics.Count - 1];
                graphics.RemoveAt(graphics.Count - 1);
                using (geometry)
                    if (shown) manager.EraseTransient(geometry, viewports);
            }

            public void Dispose()
            {
                while (graphics.Count > 0) RemoveLast();
            }
        }
    }
}
