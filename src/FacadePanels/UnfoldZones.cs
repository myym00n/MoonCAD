using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string UnfoldZoneLayer = "FP-Зоны глубины";
        private sealed record UnfoldZone(int Face, int Number, ObjectId Border, ObjectId Cloud, double Depth, int BaseCropCount = 0)
        {
            public override string ToString() => Ui.Text($"Фасад {Face:00} · зона {Number:00}", $"Façade {Face:00} · zone {Number:00}");
        }

        private sealed record ZoneDraft(List<Point3d> Points, bool Rectangle)
        {
            public Extents3d Bounds
            {
                get
                {
                    var bounds = new Extents3d(Points[0], Points[0]);
                    foreach (var point in Points) bounds.AddPoint(point);
                    return bounds;
                }
            }
            public double Depth => Points.Max(point => Math.Abs(point.Y));
        }

        private static ZoneDraft RectangleZone(double left, double bottom, double right, double top) =>
            new ZoneDraft(new List<Point3d> { new(left, bottom, 0), new(right, bottom, 0),
                new(right, top, 0), new(left, top, 0) }, true);

        private static List<ZoneDraft>[] PickUnfoldDepth(Editor editor, List<UnfoldEdge> edges, bool manual)
        {
            var zones = edges.Select(_ => new List<ZoneDraft>()).ToArray();
            if (!edges.Exists(edge => edge.Bulge == 0)) return zones;
            if (!manual)
            {
                var depth = editor.GetDouble(new PromptDoubleOptions(
                    Ui.Text("\nГлубина с каждой стороны линии стены в единицах DWG: ", "\nDepth on each side of the wall line in drawing units: "))
                    { AllowNegative = false, AllowZero = false });
                if (depth.Status != PromptStatus.OK) return null;
                for (int i = 0; i < edges.Count; i++)
                    if (edges[i].Bulge == 0)
                        zones[i].Add(RectangleZone(0, -depth.Value, edges[i].Length, depth.Value));
                return zones;
            }

            using var preview = new UnfoldDraftPreview();
            for (int i = 0; i < edges.Count; i++)
            {
                if (edges[i].Bulge != 0) continue;
                preview.Add(new Line(edges[i].Start, edges[i].End)
                    { ColorIndex = UnfoldColors[i % UnfoldColors.Length] });
                editor.WriteMessage(Ui.Text($"\nФасад {i + 1} из {edges.Count}. Можно задать несколько зон, для перехода дальше нажми Enter.", $"\nFaçade {i + 1} of {edges.Count}. Draw as many zones as needed, then press Enter for the next façade."));
                var pickedZones = PickFaceZones(editor, edges[i], preview);
                if (pickedZones == null) return null;
                zones[i].AddRange(pickedZones);
            }
            if (zones.Any(list => list.Count > 0)) return zones;
            editor.WriteMessage(Ui.Text("\nНе задано ни одной зоны глубины.", "\nNo depth zones were defined."));
            return null;
        }

        private static List<ZoneDraft> PickFaceZones(Editor editor, UnfoldEdge edge, UnfoldDraftPreview preview)
        {
            var zones = new List<ZoneDraft>();
            var frame = UnfoldPlan(edge, edge.Start.Z);
            editor.CurrentUserCoordinateSystem = frame;
            editor.Command("_.PLAN", "_Current");
            double pad = edge.Length * 0.22;
            ZoomUnfold(editor, 0, edge.Length, -pad, pad, pad);
            preview.Add(new Line(Point3d.Origin.TransformBy(frame),
                new Point3d(edge.Length, 0, 0).TransformBy(frame)) { ColorIndex = 2 });
            while (true)
            {
                var mode = new PromptKeywordOptions(Ui.Text("\nНовая зона [Прямоугольник/Полилиния] <Enter — следующий фасад>: ", "\nNew zone [Rectangle/Polygon] <Enter for next façade>: "))
                    { AllowNone = true, AppendKeywordsToMessage = false };
                AddRussianKeyword(mode.Keywords, "Rectangle", "Прямоугольник");
                AddRussianKeyword(mode.Keywords, "Polygon", "Полилиния");
                var choice = editor.GetKeywords(mode);
                if (choice.Status == PromptStatus.None) return zones;
                if (choice.Status != PromptStatus.OK) return null;
                var zone = KeywordName(choice) == "Rectangle" ? PickZoneRectangle(editor)
                    : PickUnfoldPolygon(editor, Ui.Text("зоны", "of the zone"), 0) is List<Point3d> polygon ? new ZoneDraft(polygon, false) : null;
                if (zone == null) return null;
                if (!CrossesUnfoldEdge(zone, edge.Length))
                {
                    editor.WriteMessage(Ui.Text("\nЗона должна пересечь жёлтую линию в пределах выбранного фасада.", "\nThe zone must cross the yellow line within the selected façade."));
                    continue;
                }
                zones.Add(zone);
                preview.Add(MakeZoneBorder(zone, frame, 4));
            }
        }

        private static ZoneDraft PickZoneRectangle(Editor editor)
        {
            var a = editor.GetPoint(Ui.Text("\nПервый угол зоны: ", "\nFirst corner of the zone: "));
            if (a.Status != PromptStatus.OK) return null;
            var b = editor.GetCorner(Ui.Text("\nПротивоположный угол зоны: ", "\nOpposite corner of the zone: "), a.Value);
            if (b.Status != PromptStatus.OK) return null;
            return RectangleZone(Math.Min(a.Value.X, b.Value.X), Math.Min(a.Value.Y, b.Value.Y),
                Math.Max(a.Value.X, b.Value.X), Math.Max(a.Value.Y, b.Value.Y));
        }

        private static List<Point3d> PickUnfoldPolygon(Editor editor, string name, double elevation)
        {
            using var markers = new PickMarkers();
            using var draft = new UnfoldDraftPreview();
            var frame = editor.CurrentUserCoordinateSystem;
            var points = new List<Point3d>();
            while (true)
            {
                var options = new PromptPointOptions(points.Count == 0 ? Ui.Text($"\nПервая вершина {name}: ", $"\nFirst vertex {name}: ")
                    : Ui.Text("\nСледующая вершина <Enter или щелчок по первой вершине — замкнуть>: ", "\nNext vertex <Enter or click the first vertex to close>: "))
                    { AllowNone = points.Count > 0 };
                if (points.Count > 0)
                {
                    options.BasePoint = points[points.Count - 1];
                    options.UseBasePoint = true;
                    AddUndoPointKeyword(options, points.Count);
                    if (points.Count >= 3) AddRussianKeyword(options.Keywords, "Close", "Замкнуть");
                }
                var next = editor.GetPoint(options);
                if (next.Status == PromptStatus.Keyword && KeywordName(next) == "Undo")
                {
                    if (points.Count > 1) draft.RemoveLast();
                    points.RemoveAt(points.Count - 1);
                    markers.RemoveLast();
                    continue;
                }
                if (next.Status == PromptStatus.None ||
                    (next.Status == PromptStatus.Keyword && KeywordName(next) == "Close"))
                {
                    if (points.Count >= 3) break;
                    editor.WriteMessage(Ui.Text("\nДля замыкания нужны хотя бы три разные вершины.", "\nAt least three distinct vertices are required to close the contour."));
                    continue;
                }
                if (next.Status != PromptStatus.OK) return null;
                var point = new Point3d(next.Value.X, next.Value.Y, elevation);
                if (points.Count > 0)
                {
                    if (points.Count >= 3 && NearUnfoldStart(editor, frame, point, points[0])) break;
                    if (PlanDistance(point, points[points.Count - 1]) < 1e-8) continue;
                    draft.Add(new Line(points[points.Count - 1].TransformBy(frame), point.TransformBy(frame)) { ColorIndex = 4 });
                }
                points.Add(point);
                markers.Add(editor, next.Value, points.Count == 1);
            }
            editor.WriteMessage(Ui.Text($"\nКонтур замкнут. Вершин: {points.Count}.", $"\nContour closed. Vertices: {points.Count}."));
            return points;
        }

        private static bool NearUnfoldStart(Editor editor, Matrix3d frame, Point3d point, Point3d start)
        {
            if (PlanDistance(point, start) < 1e-8) return true;
            int viewport = Convert.ToInt32(Acad.GetSystemVariable("CVPORT"));
            var a = editor.PointToScreen(point.TransformBy(frame), viewport);
            var b = editor.PointToScreen(start.TransformBy(frame), viewport);
            double dx = (double)a.X - b.X, dy = (double)a.Y - b.Y;
            return dx * dx + dy * dy <= 10 * 10;
        }

        private static bool CrossesUnfoldEdge(ZoneDraft zone, double length)
        {
            var bounds = zone.Bounds;
            const double tolerance = 1e-8;
            if (bounds.MinPoint.Y >= -tolerance || bounds.MaxPoint.Y <= tolerance) return false;
            List<double> Crossings(double y)
            {
                var hits = new List<double>();
                for (int i = 0; i < zone.Points.Count; i++)
                {
                    var a = zone.Points[i];
                    var b = zone.Points[(i + 1) % zone.Points.Count];
                    if ((a.Y > y) == (b.Y > y)) continue;
                    hits.Add(a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
                }
                hits.Sort();
                return hits;
            }
            var outside = Crossings(-tolerance);
            var inside = Crossings(tolerance);
            for (int a = 1, b = 1; a < outside.Count && b < inside.Count;)
            {
                double start = Math.Max(0, Math.Max(outside[a - 1], inside[b - 1]));
                double finish = Math.Min(length, Math.Min(outside[a], inside[b]));
                if (finish - start > tolerance) return true;
                if (outside[a] <= inside[b]) a += 2;
                else b += 2;
            }
            return false;
        }

        private static Vector3d UnfoldTangent(UnfoldEdge edge) =>
            new Vector3d(edge.End.X - edge.Start.X, edge.End.Y - edge.Start.Y, 0).GetNormal();

        private static Matrix3d UnfoldPlan(UnfoldEdge edge, double height)
        {
            var x = UnfoldTangent(edge);
            var up = Vector3d.ZAxis;
            return Projection(new Point3d(edge.Start.X, edge.Start.Y, height), x, up.CrossProduct(x), up);
        }

        private static Matrix3d UnfoldFrontTransform(UnfoldEdge edge, double x, double y, double height)
        {
            var origin = new Point3d(edge.Start.X, edge.Start.Y, height);
            var tangent = UnfoldTangent(edge);
            var up = Vector3d.ZAxis;
            var front = Projection(origin, tangent, up, tangent.CrossProduct(up));
            return Matrix3d.Displacement(new Vector3d(x, y, 0)) * front.Inverse();
        }

        private static void SetUnfoldCropView(Editor editor, Matrix3d frame, Extents3d bounds)
        {
            editor.CurrentUserCoordinateSystem = frame;
            using var view = editor.GetCurrentView();
            var axes = frame.CoordinateSystem3d;
            var defaultAxes = Matrix3d.PlaneToWorld(axes.Zaxis).CoordinateSystem3d;
            double aspect = view.Width / view.Height;
            var span = bounds.MaxPoint - bounds.MinPoint;
            view.PerspectiveEnabled = false;
            view.FrontClipEnabled = false;
            view.BackClipEnabled = false;
            view.ViewDirection = axes.Zaxis;
            view.ViewTwist = -Math.Atan2(axes.Xaxis.DotProduct(defaultAxes.Yaxis), axes.Xaxis.DotProduct(defaultAxes.Xaxis));
            view.Target = (bounds.MinPoint + span / 2).TransformBy(frame);
            view.CenterPoint = new Point2d(0, 0);
            view.Height = Math.Max(Math.Max(span.Y, span.X / aspect) * 1.25, 1e-6);
            view.Width = view.Height * aspect;
            editor.SetCurrentView(view);
        }

        private static Polyline MakeZoneBorder(ZoneDraft zone, Matrix3d plan, short color)
        {
            var border = new Polyline { Closed = true, ColorIndex = color };
            foreach (var point in zone.Points)
                border.AddVertexAt(border.NumberOfVertices, new Point2d(point.X, point.Y), 0, 0, 0);
            border.TransformBy(plan);
            return border;
        }

        private static void CropUnfoldZone(Editor editor, ObjectId cloud, ZoneDraft zone)
        {
            if (zone.Rectangle)
            {
                CropSectionRect(editor, cloud, zone.Bounds);
                return;
            }
            var arguments = new List<object> { "_.POINTCLOUDCROP", cloud, "_P" };
            foreach (var point in zone.Points)
            {
                arguments.Add("_non");
                arguments.Add(point);
            }
            arguments.Add("");
            arguments.Add("_Inside");
            CropSectionCloud(editor, cloud, arguments.ToArray());
        }
    }
}
