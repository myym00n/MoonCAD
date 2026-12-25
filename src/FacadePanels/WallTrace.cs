using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        [CommandMethod("FPWALLTRACE")]
        public void TraceRoomByWallSamples()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            editor.WriteMessage(Ui.Text(
                "\nОбходи комнату по порядку. Укажи две или больше точек на каждой грани. Enter переходит к следующей стене.",
                "\nWork around the room in order. Pick two or more points on each face. Enter moves to the next wall."));

            var completed = new List<Point2d[]>();
            var samples = new List<Point2d>();
            using var markers = new PickMarkers();
            while (true)
            {
                var options = new PromptPointOptions(Ui.Text(
                    $"\nСтена {completed.Count + 1}, точка {samples.Count + 1}: ",
                    $"\nWall {completed.Count + 1}, point {samples.Count + 1}: "))
                    { AllowNone = samples.Count >= 2 };
                AddUndoPointKeyword(options, samples.Count + completed.Count);
                if (completed.Count >= 3 || (completed.Count == 2 && samples.Count >= 2))
                    AddRussianKeyword(options.Keywords, "Finish", "Готово");

                var result = editor.GetPoint(options);
                if (result.Status == PromptStatus.None)
                {
                    completed.Add(samples.ToArray());
                    samples.Clear();
                    continue;
                }
                if (result.Status == PromptStatus.Keyword)
                {
                    if (KeywordName(result) == "Undo")
                    {
                        if (samples.Count == 0)
                        {
                            samples.AddRange(completed[completed.Count - 1]);
                            completed.RemoveAt(completed.Count - 1);
                        }
                        samples.RemoveAt(samples.Count - 1);
                        markers.RemoveLast();
                        continue;
                    }
                    if (samples.Count == 1)
                    {
                        editor.WriteMessage(Ui.Text("\nУкажи ещё одну точку на стене или отмени первую.",
                            "\nPick one more point on the wall or undo the first."));
                        continue;
                    }
                    if (samples.Count >= 2) completed.Add(samples.ToArray());
                    break;
                }
                if (result.Status != PromptStatus.OK) return;
                var point = To2d(result.Value);
                if (samples.Exists(sample => sample.GetDistanceTo(point) <= 1e-8)) continue;
                markers.Add(editor, result.Value, samples.Count == 0);
                samples.Add(point);
            }

            markers.Dispose();
            var walls = new List<RoomWall>(completed.Count);
            foreach (var wall in completed) walls.Add(FitPickedRoomWall(wall));
            SaveRoomOutline(doc, walls);
        }

        private static RoomWall FitPickedRoomWall(Point2d[] points)
        {
            var origin = points[0];
            double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0, sumYY = 0;
            foreach (var point in points)
            {
                double x = point.X - origin.X, y = point.Y - origin.Y;
                sumX += x;
                sumY += y;
                sumXX += x * x;
                sumXY += x * y;
                sumYY += y * y;
            }
            double xx = sumXX - sumX * sumX / points.Length;
            double xy = sumXY - sumX * sumY / points.Length;
            double yy = sumYY - sumY * sumY / points.Length;
            double angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
            var center = origin + new Vector2d(sumX / points.Length, sumY / points.Length);
            return new RoomWall(center, new Vector2d(Math.Cos(angle), Math.Sin(angle)));
        }
    }
}
