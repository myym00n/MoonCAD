using System;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;

namespace FacadePanels
{
    public partial class Commands
    {
        [CommandMethod("FPSECTION", CommandFlags.UsePickSet)]
        public void ProjectSection() => StartSection(SectionMode.Band);

        private static bool ConfigureFacadeCut(Document doc, ObjectId frontId, Extents3d bounds)
        {
            var editor = doc.Editor;
            var orientation = new PromptKeywordOptions(Ui.Text("\nКакими линиями ограничить сечение: ", "\nWhich lines should bound the section: "));
            AddRussianKeyword(orientation.Keywords, "Horizontal", "Горизонтальными");
            AddRussianKeyword(orientation.Keywords, "Vertical", "Вертикальными");
            orientation.Keywords.Default = "Horizontal";
            var choice = editor.GetKeywords(orientation);
            if (choice.Status != PromptStatus.OK && choice.Status != PromptStatus.None) return false;
            bool plan = KeywordName(choice, "Horizontal") != "Vertical";

            double span = Math.Max(bounds.MaxPoint.X - bounds.MinPoint.X, bounds.MaxPoint.Y - bounds.MinPoint.Y);
            if (span < 1e-8) return false;
            double pad = span * 0.1;
            ZoomWindow(editor, bounds.MinPoint.X - pad, bounds.MinPoint.Y - pad,
                bounds.MaxPoint.X + pad, bounds.MaxPoint.Y + pad);

            var first = editor.GetPoint(plan ? Ui.Text("\nУкажи высоту первой границы сечения: ", "\nPick the elevation of the first section boundary: ")
                : Ui.Text("\nУкажи положение первой вертикальной границы: ", "\nPick the position of the first vertical boundary: "));
            if (first.Status != PromptStatus.OK) return false;
            double firstCoordinate = plan ? first.Value.Y : first.Value.X;
            var firstLimit = SectionLimit(bounds, plan, firstCoordinate);
            (Point3d Start, Point3d End) secondLimit;
            (CutSide Side, ObjectId Front, double Shift)? projection;
            var manager = TransientManager.CurrentTransientManager;
            var viewports = new IntegerCollection();
            using (var firstLine = new Line(firstLimit.Start, firstLimit.End) { ColorIndex = 2 })
            {
                bool shown = manager?.AddTransient(firstLine, TransientDrawingMode.DirectTopmost, 128, viewports) == true;
                try
                {
                    var second = editor.GetPoint(plan ? Ui.Text("\nУкажи высоту второй границы сечения: ", "\nPick the elevation of the second section boundary: ")
                        : Ui.Text("\nУкажи положение второй вертикальной границы: ", "\nPick the position of the second vertical boundary: "));
                    if (second.Status != PromptStatus.OK) return false;
                    double secondCoordinate = plan ? second.Value.Y : second.Value.X;
                    secondLimit = SectionLimit(bounds, plan, secondCoordinate);
                    using (var secondLine = new Line(secondLimit.Start, secondLimit.End) { ColorIndex = 2 })
                    {
                        bool secondShown = manager?.AddTransient(secondLine, TransientDrawingMode.DirectTopmost, 128, viewports) == true;
                        try
                        {
                            projection = PickSectionProjection(doc, frontId, bounds, plan, firstCoordinate, secondCoordinate);
                        }
                        finally
                        {
                            if (secondShown) manager.EraseTransient(secondLine, viewports);
                        }
                    }
                }
                finally
                {
                    if (shown) manager.EraseTransient(firstLine, viewports);
                }
            }
            if (projection.HasValue)
            {
                var (side, front, shift) = projection.Value;
                double a = plan ? firstLimit.Start.Y : firstLimit.Start.X;
                double b = plan ? secondLimit.Start.Y : secondLimit.Start.X;
                var cut = new SavedCut(NewCutKey(), "", frontId, side, a / 2 + b / 2, Math.Abs(a - b), shift, bounds,
                    Reference: front);
                if (!ShowFacadeCut(doc, cut)) return false;
                SaveNewCut(doc, cut);
                return true;
            }
            return false;
        }

        private static (Point3d Start, Point3d End) SectionLimit(Extents3d bounds, bool plan, double coordinate) =>
            plan ? (new Point3d(bounds.MinPoint.X, coordinate, 0), new Point3d(bounds.MaxPoint.X, coordinate, 0))
                : (new Point3d(coordinate, bounds.MinPoint.Y, 0), new Point3d(coordinate, bounds.MaxPoint.Y, 0));

        private static bool ConfigureFacadeHeight(Document doc, ObjectId source, Extents3d area, SectionAlignment alignment)
        {
            double middle = (area.MinPoint.Y + area.MaxPoint.Y) / 2;
            double elevationOffset = alignment.Layout == null ? 0
                : alignment.ToFront.Y + alignment.Layout.WorldDatum - alignment.Layout.Datum;
            string label = alignment.Layout == null ? Ui.Text("Y на фасаде", "façade Y") : Ui.Text("отметка Z исходного облака", "source cloud Z elevation");
            var level = PromptSliceNumber(doc.Editor, Ui.Text($"\nВысота центра сечения ({label}): ", $"\nSection center elevation ({label}): "), middle + elevationOffset, false);
            if (!level.HasValue) return false;
            double suggested = Math.Max((area.MaxPoint.Y - area.MinPoint.Y) * 0.02, 1e-6);
            var thickness = PromptSliceNumber(doc.Editor, Ui.Text("\nПолная толщина сечения в единицах DWG: ", "\nFull section thickness in drawing units: "), suggested, true);
            return thickness.HasValue && CreateAxialSection(doc, source, area, true, level.Value - elevationOffset, thickness.Value);
        }

        private static bool CreateAxialSection(Document doc, ObjectId source, Extents3d area, bool plan,
            double center, double thickness)
        {
            var projection = PickSectionProjection(doc, source, area, plan, center - thickness / 2, center + thickness / 2);
            if (!projection.HasValue) return false;
            var (side, front, shift) = projection.Value;
            var cut = new SavedCut(NewCutKey(), "", source, side, center, thickness, shift, area, Reference: front);
            if (!ShowFacadeCut(doc, cut)) return false;
            SaveNewCut(doc, cut);
            return true;
        }

        private static (CutSide Side, ObjectId Front, double Shift)? PickSectionProjection(
            Document doc, ObjectId source, Extents3d bounds, bool plan, double first, double second)
        {
            var editor = doc.Editor;
            var min = bounds.MinPoint;
            var max = bounds.MaxPoint;
            double bandStart = Math.Max(plan ? min.Y : min.X, Math.Min(first, second));
            double bandEnd = Math.Min(plan ? max.Y : max.X, Math.Max(first, second));
            if (bandEnd - bandStart < 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nГраницы должны образовать полосу ненулевой толщины в пределах облака.", "\nThe boundaries must define a band of nonzero thickness within the cloud."));
                return null;
            }
            var direction = new PromptKeywordOptions(Ui.Text("\nС какой стороны смотреть на сечение: ", "\nWhich side should the section be viewed from: "));
            if (plan)
            {
                AddRussianKeyword(direction.Keywords, "Top", "Сверху");
                AddRussianKeyword(direction.Keywords, "Bottom", "Снизу");
                direction.Keywords.Default = "Top";
            }
            else
            {
                AddRussianKeyword(direction.Keywords, "Left", "Слева");
                AddRussianKeyword(direction.Keywords, "Right", "Справа");
                direction.Keywords.Default = "Right";
            }
            var chosen = editor.GetKeywords(direction);
            if (chosen.Status != PromptStatus.OK && chosen.Status != PromptStatus.None) return null;
            var side = (CutSide)Enum.Parse(typeof(CutSide), KeywordName(chosen, direction.Keywords.Default));
            var placement = PickAlignedSectionPlacement(doc, source, bounds, side, bandStart, bandEnd);
            return placement.HasValue ? (side, placement.Value.Front, placement.Value.Shift) : null;
        }

        private static (Extents3d Crop, Matrix3d Transform) SectionGeometry(Extents3d bounds, CutSide side,
            double bandStart, double bandEnd, SectionAlignment reference = null)
        {
            var min = bounds.MinPoint;
            var max = bounds.MaxPoint;
            bool plan = side == CutSide.Top || side == CutSide.Bottom;
            var rotation = side switch
            {
                CutSide.Top => Projection(Point3d.Origin, Vector3d.XAxis, Vector3d.ZAxis, Vector3d.YAxis.Negate()),
                CutSide.Bottom => Projection(Point3d.Origin, Vector3d.XAxis, Vector3d.ZAxis.Negate(), Vector3d.YAxis),
                CutSide.Left => Projection(Point3d.Origin, Vector3d.ZAxis.Negate(), Vector3d.YAxis, Vector3d.XAxis),
                _ => Projection(Point3d.Origin, Vector3d.ZAxis, Vector3d.YAxis, Vector3d.XAxis.Negate())
            };
            double gap = ((max - min).Length) * 0.12;
            var crop = plan
                ? new Extents3d(new Point3d(min.X, bandStart, min.Z), new Point3d(max.X, bandEnd, max.Z))
                : new Extents3d(new Point3d(bandStart, min.Y, min.Z), new Point3d(bandEnd, max.Y, max.Z));
            var projected = crop;
            projected.TransformBy(rotation);
            double z = -projected.MaxPoint.Z - gap;
            var anchor = reference?.Bounds ?? bounds;
            var delta = reference?.ToFront ?? new Vector3d(0, 0, 0);
            var offset = side switch
            {
                CutSide.Top => new Vector3d(delta.X, anchor.MaxPoint.Y + gap - projected.MinPoint.Y, z),
                CutSide.Bottom => new Vector3d(delta.X, anchor.MinPoint.Y - gap - projected.MaxPoint.Y, z),
                CutSide.Left => new Vector3d(anchor.MinPoint.X - gap - projected.MaxPoint.X, delta.Y, z),
                _ => new Vector3d(anchor.MaxPoint.X + gap - projected.MinPoint.X, delta.Y, z)
            };
            var axes = rotation.CoordinateSystem3d;
            var suggested = Projection(Point3d.Origin + offset, axes.Xaxis, axes.Yaxis, axes.Zaxis);
            return (crop, suggested);
        }
    }
}
