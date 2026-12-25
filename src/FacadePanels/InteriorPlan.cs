using System;
using System.Collections.Generic;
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
        private readonly record struct RoomWall(Point2d Point, Vector2d Direction);

        [CommandMethod("FPROOM")]
        public void TraceRoom()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            editor.WriteMessage(Ui.Text("\nОбойди комнату по порядку. Ставь по две разнесённые точки на каждой стене. В конце нажми Enter.", "\nWork around the room in order. Pick two spaced points on each wall. Press Enter when finished."));
            var picks = new List<Point2d>();
            using var markers = new PickMarkers();
            while (true)
            {
                bool second = picks.Count % 2 != 0;
                var options = new PromptPointOptions(second
                    ? Ui.Text($"\nСтена {picks.Count / 2 + 1}. Вторая точка на той же грани: ", $"\nWall {picks.Count / 2 + 1}. Second point on the same face: ")
                    : Ui.Text(
                        $"\nСтена {picks.Count / 2 + 1}. Первая точка{(picks.Count >= 6 ? " или Enter для построения" : "")}: ",
                        $"\nWall {picks.Count / 2 + 1}. First point{(picks.Count >= 6 ? " or Enter to build" : "")}: "))
                    { AllowNone = !second && picks.Count >= 6 };
                AddUndoPointKeyword(options, picks.Count);
                var picked = editor.GetPoint(options);
                if (picked.Status == PromptStatus.None) break;
                if (picked.Status == PromptStatus.Keyword)
                {
                    picks.RemoveAt(picks.Count - 1);
                    markers.RemoveLast();
                    continue;
                }
                if (picked.Status != PromptStatus.OK) return;
                var point = To2d(picked.Value);
                if (second && point.GetDistanceTo(picks[picks.Count - 1]) < 1e-8)
                {
                    editor.WriteMessage(Ui.Text("\nПоставь вторую точку дальше вдоль этой стены.", "\nPlace the second point farther along this wall."));
                    continue;
                }
                picks.Add(point);
                markers.Add(editor, picked.Value);
            }

            markers.Dispose();
            var walls = new List<RoomWall>(picks.Count / 2);
            for (int i = 0; i < picks.Count; i += 2)
            {
                var a = picks[i];
                var b = picks[i + 1];
                var axis = b - a;
                walls.Add(new RoomWall(a + axis / 2, axis.GetNormal()));
            }
            SaveRoomOutline(doc, walls);
        }

        private static void SaveRoomOutline(Document doc, List<RoomWall> walls)
        {
            var editor = doc.Editor;
            var corners = new Point2d[walls.Count];
            for (int i = 0; i < walls.Count; i++)
            {
                var before = walls[(i + walls.Count - 1) % walls.Count];
                var after = walls[i];
                double determinant = Cross(before.Direction, after.Direction);
                if (Math.Abs(determinant) < 1e-4)
                {
                    editor.WriteMessage(Ui.Text($"\nСтены {(i + walls.Count - 1) % walls.Count + 1} и {i + 1} почти параллельны. Для прямого участка выбери одну грань.", $"\nWalls {(i + walls.Count - 1) % walls.Count + 1} and {i + 1} are nearly parallel. Use one face for a straight run."));
                    return;
                }
                double along = Cross(after.Point - before.Point, after.Direction) / determinant;
                corners[i] = before.Point + before.Direction * along;
            }
            if (!IsSimpleRoom(corners))
            {
                editor.WriteMessage(Ui.Text("\nКонтур пересекает сам себя или содержит нулевую сторону. Выбирай стены последовательно по обходу комнаты.", "\nThe outline intersects itself or has a zero-length side. Pick the walls in perimeter order."));
                return;
            }
            AddPlanPolyline(doc.Database, corners, true);
            editor.WriteMessage(Ui.Text($"\nКонтур комнаты построен. Стен: {walls.Count}.", $"\nRoom outline complete. Walls: {walls.Count}."));
        }

        private static bool IsSimpleRoom(Point2d[] points)
        {
            for (int i = 0; i < points.Length; i++)
            {
                var a = points[i];
                var edge = points[(i + 1) % points.Length] - a;
                if (edge.Length <= 1e-8) return false;
                for (int j = i + 2; j < points.Length; j++)
                {
                    if (i == 0 && j == points.Length - 1) continue;
                    var b = points[j];
                    var other = points[(j + 1) % points.Length] - b;
                    double determinant = Cross(edge, other);
                    if (Math.Abs(determinant) <= edge.Length * other.Length * 1e-10)
                    {
                        if (Math.Abs(Cross(b - a, edge)) > edge.Length * 1e-8) continue;
                        double t0 = (b - a).DotProduct(edge) / edge.LengthSqrd;
                        double t1 = (b + other - a).DotProduct(edge) / edge.LengthSqrd;
                        if (Math.Max(t0, t1) >= 0 && Math.Min(t0, t1) <= 1) return false;
                        continue;
                    }
                    double t = Cross(b - a, other) / determinant;
                    double u = Cross(b - a, edge) / determinant;
                    if (t >= 0 && t <= 1 && u >= 0 && u <= 1) return false;
                }
            }
            return true;
        }

        private static double Cross(Vector2d a, Vector2d b) => a.X * b.Y - a.Y * b.X;
        private static Point2d To2d(Point3d point) => new Point2d(point.X, point.Y);

        [CommandMethod("FPPLANWINDOW")]
        public void PlanWindow() => DrawPlanElement("Window");

        [CommandMethod("FPPLANDOOR")]
        public void PlanDoor() => DrawPlanElement("Door");

        [CommandMethod("FPPLANSTAIR")]
        public void PlanStair() => DrawPlanElement("Stair");

        private static void DrawPlanElement(string element)
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            var first = editor.GetPoint(element == "Door" ? Ui.Text("\nЩёлкни по оси петли: ", "\nPick the hinge axis: ") : Ui.Text("\nНачало длинной стороны элемента: ", "\nStart of the element's long edge: "));
            if (first.Status != PromptStatus.OK) return;
            var second = editor.GetPoint(new PromptPointOptions(element == "Door"
                ? Ui.Text("\nУкажи край закрытого полотна: ", "\nPick the edge of the closed door leaf: ") : Ui.Text("\nКонец длинной стороны элемента: ", "\nEnd of the element's long edge: "))
                { UseBasePoint = true, BasePoint = first.Value });
            if (second.Status != PromptStatus.OK) return;
            var start = To2d(first.Value);
            var end = To2d(second.Value);
            var axis = end - start;
            if (axis.Length <= 1e-8) return;
            var third = editor.GetPoint(element == "Door" ? Ui.Text("\nУкажи сторону открывания: ", "\nPick the opening side: ") : Ui.Text("\nУкажи точку на противоположной стороне: ", "\nPick a point on the opposite side: "));
            if (third.Status != PromptStatus.OK) return;
            var unit = axis.GetNormal();
            var perpendicular = new Vector2d(-unit.Y, unit.X);
            double width = (To2d(third.Value) - start).DotProduct(perpendicular);
            if (Math.Abs(width) <= 1e-8) return;
            if (element == "Door")
            {
                var open = start + perpendicular * (Math.Sign(width) * axis.Length);
                var leaf = new Polyline(3);
                leaf.AddVertexAt(0, start, 0, 0, 0);
                leaf.AddVertexAt(1, open, -Math.Sign(width) * Math.Tan(Math.PI / 8), 0, 0);
                leaf.AddVertexAt(2, end, 0, 0, 0);
                using (leaf) AppendPlanEntities(doc.Database, new Entity[] { leaf });
                return;
            }
            var across = perpendicular * width;
            var points = new[] { start, end, end + across, start + across };
            if (element == "Window")
            {
                AddPlanPolyline(doc.Database, points, true);
                return;
            }
            var divisions = editor.GetInteger(new PromptIntegerOptions(Ui.Text("\nЧисло равных проступей прямого марша: ", "\nNumber of equal treads in the straight flight: "))
            {
                LowerLimit = 1,
                UpperLimit = 200
            });
            if (divisions.Status != PromptStatus.OK) return;
            using (var outline = PlanPolyline(points, true))
            {
                var entities = new List<Entity> { outline };
                try
                {
                    for (int i = 1; i < divisions.Value; i++)
                    {
                        var a = start + axis * ((double)i / divisions.Value);
                        var b = a + across;
                        entities.Add(new Line(new Point3d(a.X, a.Y, 0), new Point3d(b.X, b.Y, 0)));
                    }
                    AppendPlanEntities(doc.Database, entities);
                }
                finally
                {
                    for (int i = 1; i < entities.Count; i++) entities[i].Dispose();
                }
            }
        }

        private static void AddPlanPolyline(Database db, IReadOnlyList<Point2d> points, bool closed)
        {
            using (var outline = PlanPolyline(points, closed))
                AppendPlanEntities(db, new Entity[] { outline });
        }

        private static Polyline PlanPolyline(IReadOnlyList<Point2d> points, bool closed)
        {
            var outline = new Polyline(points.Count);
            for (int i = 0; i < points.Count; i++) outline.AddVertexAt(i, points[i], 0, 0, 0);
            outline.Closed = closed;
            return outline;
        }

        private static void AppendPlanEntities(Database db, IReadOnlyList<Entity> entities)
        {
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
                foreach (var entity in entities)
                {
                    entity.SetDatabaseDefaults(db);
                    model.AppendEntity(entity);
                    tr.AddNewlyCreatedDBObject(entity, true);
                }
                tr.Commit();
            }
        }
    }
}
