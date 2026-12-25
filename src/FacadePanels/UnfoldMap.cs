using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private static UnfoldMap unfoldMap;
        private sealed record UnfoldMapFace(int Number, Color Color, Point2d[] Points);

        private static void RefreshUnfoldMap(Transaction tr, UnfoldLayout layout)
        {
            var map = new List<UnfoldMapFace>();
            if (layout != null)
                foreach (var face in layout.Faces)
                {
                    if (!Exists(face.Plan) || tr.GetObject(face.Plan, OpenMode.ForRead) is not Curve curve) continue;
                    int steps = face.Curved ? 32 : 1;
                    var points = new Point2d[steps + 1];
                    for (int i = 0; i <= steps; i++)
                    {
                        if (i == steps && curve.Closed)
                        {
                            points[i] = points[0];
                            break;
                        }
                        double parameter = curve.StartParam + (curve.EndParam - curve.StartParam) * i / steps;
                        var p = curve.GetPointAtParameter(parameter);
                        points[i] = new Point2d(p.X, p.Y);
                    }
                    var color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(
                        Autodesk.AutoCAD.Colors.ColorMethod.ByAci, UnfoldColors[(face.Number - 1) % UnfoldColors.Length]);
                    map.Add(new UnfoldMapFace(face.Number, color.ColorValue, points));
                }
            unfoldMap.SetFaces(map);
        }

        // AutoCAD can assign a transparent background to the hosted palette page.
        private sealed class UnfoldMap : UserControl
        {
            private List<UnfoldMapFace> faces = new();
            private const TextFormatFlags LabelFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            private int pad, w, h;
            public UnfoldMap()
            {
                Height = 190;
                Font = new System.Drawing.Font("Segoe UI", 12F, FontStyle.Bold);
                AutoScroll = true;
                BackColor = Color.FromArgb(25, 32, 38);
                DoubleBuffered = true;
                ResizeRedraw = true;
            }

            public void SetFaces(List<UnfoldMapFace> data)
            {
                faces = data;
                UpdateMapSize();
                Invalidate();
            }

            protected override void OnResize(EventArgs e)
            {
                base.OnResize(e);
                UpdateMapSize();
            }

            private void UpdateMapSize()
            {
                if (faces == null || faces.Count == 0) { AutoScrollMinSize = Size.Empty; return; }
                pad = Math.Max(3, (int)Math.Ceiling(DeviceDpi / 24d));
                var metrics = TextRenderer.MeasureText(new string('8', faces.Max(f => f.Number).ToString().Length),
                    Font, Size.Empty, LabelFlags);
                h = metrics.Height + 2 * pad;
                w = Math.Max(h, metrics.Width + 4 * pad);
                int columns = Math.Max(1, (ClientSize.Width - pad) / (w + pad));
                int rows = (faces.Count + columns - 1) / columns;
                var size = new Size(0, Math.Max(5, rows * 2 + 2) * (h + pad) + pad);
                if (AutoScrollMinSize != size) AutoScrollMinSize = size;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (faces.Count == 0)
                {
                    var captionBounds = Rectangle.Inflate(ClientRectangle, -8, 0);
                    if (captionBounds.Width > 0)
                        TextRenderer.DrawText(e.Graphics, Ui.Text("Создай развёртку по контуру", "Unfold a building from its footprint"),
                            Font, captionBounds, Color.Gainsboro,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                    return;
                }
                var samples = faces.SelectMany(face => face.Points).ToArray();
                double minX = samples.Min(p => p.X), maxX = samples.Max(p => p.X);
                double minY = samples.Min(p => p.Y), maxY = samples.Max(p => p.Y);
                var center = new Point2d(minX + (maxX - minX) / 2, minY + (maxY - minY) / 2);
                var area = new Rectangle(AutoScrollPosition.X, AutoScrollPosition.Y,
                    ClientSize.Width, Math.Max(ClientSize.Height, AutoScrollMinSize.Height));
                if (area.Width < w + 2 * pad || area.Height < h + 2 * pad) return;
                double scale = Math.Min(Math.Max(area.Width / 3, area.Width - 2 * w - 6 * pad) / Math.Max(maxX - minX, 1e-8),
                    Math.Max(area.Height / 3, area.Height - 2 * h - 6 * pad) / Math.Max(maxY - minY, 1e-8));
                PointF Screen(Point2d p) => new((float)(area.Left + area.Width / 2d + (p.X - center.X) * scale),
                    (float)(area.Top + area.Height / 2d - (p.Y - center.Y) * scale));
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                foreach (var face in faces)
                {
                    using var pen = new Pen(face.Color, pad);
                    e.Graphics.DrawLines(pen, face.Points.Select(Screen).ToArray());
                }
                var labels = new List<(Rectangle Box, UnfoldMapFace Face, PointF Anchor)>();
                // Place short segments first so longer edges can use the space alongside them.
                var edges = faces.Select(face => (Face: face, Points: face.Points.Select(Screen).ToArray())).ToList();
                bool CoversEdge(Rectangle box)
                {
                    foreach (var edge in edges)
                        for (int i = 1; i < edge.Points.Length; i++)
                        {
                            var a = edge.Points[i - 1];
                            var b = edge.Points[i];
                            if (Math.Max(a.X, b.X) < box.Left || Math.Min(a.X, b.X) > box.Right ||
                                Math.Max(a.Y, b.Y) < box.Top || Math.Min(a.Y, b.Y) > box.Bottom) continue;
                            float dx = b.X - a.X, dy = b.Y - a.Y;
                            float cross = dx * (box.Y + h / 2f - a.Y) - dy * (box.X + w / 2f - a.X);
                            if (2 * Math.Abs(cross) <= Math.Abs(dx) * h + Math.Abs(dy) * w) return true;
                        }
                    return false;
                }
                // Retry using grid positions only if free placement leaves no room for a label.
                for (int pass = 0; pass < 2; pass++)
                {
                    labels.Clear();
                    foreach (var face in faces.OrderBy(f => f.Points[0].GetDistanceTo(f.Points[f.Points.Length - 1])))
                        if (!PlaceLabel(face, pass == 0)) break;
                    if (labels.Count == faces.Count) break;
                }
                bool PlaceLabel(UnfoldMapFace face, bool free)
                {
                    int mid = face.Points.Length / 2;
                    var a = face.Points[Math.Max(0, mid - 1)];
                    var b = face.Points[mid];
                    var p = Screen(face.Points.Length == 2 ? a + (b - a) / 2 : b);
                    var d = b - a;
                    if (d.Length < 1e-8) d = new Vector2d(1, 0);
                    var normal = d.GetNormal();
                    Rectangle box = default;
                    double radius = (w * Math.Abs(normal.Y) + h * Math.Abs(normal.X)) / 2 + 2 * pad;
                    double best = double.MaxValue;
                    void TryPosition(double x, double y)
                    {
                        var candidate = new Rectangle((int)Math.Round(x - w / 2d), (int)Math.Round(y - h / 2d), w, h);
                        var padded = Rectangle.Inflate(candidate, pad, pad);
                        if (!area.Contains(padded)) return;
                        double score = (x - p.X) * (x - p.X) + (y - p.Y) * (y - p.Y);
                        if (score >= best || labels.Exists(label => label.Box.IntersectsWith(padded))) return;
                        if (CoversEdge(candidate)) score += (double)area.Width * area.Width + (double)area.Height * area.Height;
                        if (score < best) { box = candidate; best = score; }
                    }
                    if (free)
                    {
                        TryPosition(p.X + radius * normal.Y, p.Y + radius * normal.X);
                        TryPosition(p.X - radius * normal.Y, p.Y - radius * normal.X);
                    }
                    if (best > radius * radius + 1)
                    {
                        for (int y = area.Top + pad; y + h + pad <= area.Bottom; y += h + pad)
                            for (int x = area.Left + pad; x + w + pad <= area.Right; x += w + pad)
                                TryPosition(x + w / 2d, y + h / 2d);
                    }
                    if (box.IsEmpty) return false;
                    labels.Add((box, face, p));
                    return true;
                }
                foreach (var (box, face, p) in labels)
                {
                    using var leader = new Pen(face.Color, Math.Max(1, pad / 2f));
                    e.Graphics.DrawLine(leader, p, new PointF(box.X + w / 2f, box.Y + h / 2f));
                }
                using var fill = new SolidBrush(Color.FromArgb(22, 29, 36));
                foreach (var (box, face, _) in labels)
                {
                    e.Graphics.FillRectangle(fill, box);
                    using var border = new Pen(face.Color, Math.Max(1, pad / 2f));
                    e.Graphics.DrawRectangle(border, box);
                    TextRenderer.DrawText(e.Graphics, face.Number.ToString(), Font, box, Color.White, LabelFlags);
                }
            }
        }

        [CommandMethod("FPUNFOLDGUIDES")]
        public void ToggleUnfoldGuides()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (!InModel(doc.Editor)) return;
            var db = doc.Database;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var table = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                string[] names = { UnfoldGuideLayer, UnfoldDatumLayer, UnfoldZoneLayer, "FP-Контур развёртки",
                    GuidesLayer, DatumLayer, "FP-Линия отметки", "FP-Границы сечения" };
                var layers = names.Where(table.Has).Select(name => table[name]).ToArray();
                if (layers.Length == 0) return;
                bool hide = layers.Any(id => !((LayerTableRecord)tr.GetObject(id, OpenMode.ForRead)).IsOff);
                foreach (var id in layers)
                    ((LayerTableRecord)tr.GetObject(id, OpenMode.ForWrite)).IsOff = hide;
                tr.Commit();
                doc.Editor.WriteMessage(hide ? Ui.Text("\nВспомогательные линии скрыты.", "\nGuide lines hidden.") : Ui.Text("\nВспомогательные линии показаны.", "\nGuide lines shown."));
            }
            doc.Editor.Regen();
        }

        [CommandMethod("FPUNFOLDMAP")]
        public void ShowUnfoldMap()
        {
            ShowToolPalette(false);
            palette?.Activate(4);
        }
    }
}
