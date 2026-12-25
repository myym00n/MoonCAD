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
        private enum SectionMode { Choose, Level, Band, Line }

        [CommandMethod("FPSECTIONAREA", CommandFlags.UsePickSet)]
        public void CreateSectionInArea() => StartSection(SectionMode.Choose);

        [CommandMethod("FPSECTIONLINE", CommandFlags.UsePickSet)]
        public void CreateSectionFromLine() => StartSection(SectionMode.Line);

        private static void StartSection(SectionMode mode)
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var selected = editor.SelectImplied();
            ObjectId pickedCloud = selected.Status == PromptStatus.OK && selected.Value.Count == 1 &&
                selected.Value[0].ObjectId.ObjectClass.DxfName == CloudDxfName ? selected.Value[0].ObjectId : ObjectId.Null;
            var source = !pickedCloud.IsNull ? pickedCloud
                : mode == SectionMode.Level ? FindLayoutSource(doc) : FindCloud(editor);
            if (source.IsNull) return;
            if (!IsStableSectionSource(doc, source)) return;
            editor.SetImpliedSelection(Array.Empty<ObjectId>());
            using var previousView = editor.GetCurrentView();
            var previousUcs = editor.CurrentUserCoordinateSystem;
            var follow = Acad.GetSystemVariable("UCSFOLLOW");
            bool applied = false;
            try
            {
                Acad.SetSystemVariable("UCSFOLLOW", 0);
                var area = PickSectionArea(doc, source);
                if (!area.HasValue) return;
                if (mode == SectionMode.Choose)
                {
                    var options = new PromptKeywordOptions(Ui.Text("\nКак построить сечение в выбранной области: ", "\nHow should the section be built in the selected area: "));
                    AddRussianKeyword(options.Keywords, "Level", "Отметка");
                    AddRussianKeyword(options.Keywords, "Band", "Полоса");
                    AddRussianKeyword(options.Keywords, "Line", "Линия");
                    options.Keywords.Default = "Level";
                    var answer = editor.GetKeywords(options);
                    if (answer.Status != PromptStatus.OK && answer.Status != PromptStatus.None) return;
                    mode = (SectionMode)Enum.Parse(typeof(SectionMode), KeywordName(answer, "Level"));
                }
                applied = mode switch
                {
                    SectionMode.Level => AlignSection(doc.Database, source) is SectionAlignment alignment
                        ? ConfigureFacadeHeight(doc, source, area.Value, alignment)
                        : ConfigureInteriorSlice(doc, source, area.Value),
                    SectionMode.Band => ConfigureFacadeCut(doc, source, area.Value),
                    _ => ConfigureLineCut(doc, source, area.Value)
                };
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) when (ex.ErrorStatus == ErrorStatus.UserBreak) { }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                editor.WriteMessage(Ui.Text("\nНе удалось построить сечение. AutoCAD: ", "\nCould not create the section. AutoCAD: ") + ex.ErrorStatus);
            }
            catch (InvalidOperationException ex) { editor.WriteMessage("\n" + ex.Message); }
            finally
            {
                if (!applied)
                {
                    editor.CurrentUserCoordinateSystem = previousUcs;
                    editor.SetCurrentView(previousView);
                }
                Acad.SetSystemVariable("UCSFOLLOW", follow);
            }
        }

        private static bool IsStableSectionSource(Document doc, ObjectId source)
        {
            using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();
            var dict = (DBDictionary)tr.GetObject(doc.Database.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (ReadWorkingViews(tr, dict).Exists(view => view.Preview == source))
            {
                doc.Editor.WriteMessage(Ui.Text("\nВыбери исходное облако или фасад вместо рабочего фрагмента.", "\nSelect the source cloud or façade rather than a working fragment."));
                return false;
            }
            if (!dict.Contains(FocusKey)) return true;
            using var state = ((Xrecord)tr.GetObject(dict.GetAt(FocusKey), OpenMode.ForRead)).Data;
            if (!Equals(state.AsArray()[1].Value, source)) return true;
            doc.Editor.WriteMessage(Ui.Text("\nВыбери исходное облако или фасад. Текущий предпросмотр можно закрыть на панели «Сечения».", "\nSelect the source cloud or a façade. You can close the active preview in the Sections palette."));
            return false;
        }

        private static Extents3d? PickSectionArea(Document doc, ObjectId source)
        {
            var editor = doc.Editor;
            var reference = AlignSection(doc.Database, source);
            var bounds = reference?.Layout == null ? SectionCloudBounds(doc.Database, source) : reference.Bounds;
            if (reference?.Layout != null) bounds.TransformBy(Matrix3d.Displacement(reference.ToFront.Negate()));
            PlanSectionArea(editor, Matrix3d.Identity, bounds);
            while (true)
            {
                var a = editor.GetPoint(new PromptPointOptions(
                    Ui.Text("\nПервый угол рабочей области <Enter — всё облако>: ", "\nFirst corner of the working area <Enter for the entire cloud>: ")) { AllowNone = true });
                if (a.Status == PromptStatus.None) return bounds;
                if (a.Status != PromptStatus.OK) return null;
                var b = editor.GetCorner(Ui.Text("\nПротивоположный угол рабочей области: ", "\nOpposite corner of the working area: "), a.Value);
                if (b.Status != PromptStatus.OK) return null;
                var min = new Point3d(Math.Max(bounds.MinPoint.X, Math.Min(a.Value.X, b.Value.X)),
                    Math.Max(bounds.MinPoint.Y, Math.Min(a.Value.Y, b.Value.Y)), bounds.MinPoint.Z);
                var max = new Point3d(Math.Min(bounds.MaxPoint.X, Math.Max(a.Value.X, b.Value.X)),
                    Math.Min(bounds.MaxPoint.Y, Math.Max(a.Value.Y, b.Value.Y)), bounds.MaxPoint.Z);
                if (max.X - min.X > 1e-8 && max.Y - min.Y > 1e-8) return new Extents3d(min, max);
                editor.WriteMessage(Ui.Text("\nРамка должна пересекать облако и иметь ненулевую ширину и длину.", "\nThe outline must intersect the cloud and have nonzero width and length."));
            }
        }

        private static Extents3d SectionCloudBounds(Database db, ObjectId source)
        {
            using var tr = db.TransactionManager.StartOpenCloseTransaction();
            return ((PointCloudEx)tr.GetObject(source, OpenMode.ForRead)).GeometricExtents;
        }

        private static void PlanSectionArea(Editor editor, Matrix3d frame, Extents3d area)
        {
            editor.CurrentUserCoordinateSystem = frame;
            editor.Command("_.PLAN", "_Current");
            double pad = Math.Max(area.MaxPoint.X - area.MinPoint.X, area.MaxPoint.Y - area.MinPoint.Y) * 0.1;
            ZoomWindow(editor, area.MinPoint.X - pad, area.MinPoint.Y - pad,
                area.MaxPoint.X + pad, area.MaxPoint.Y + pad);
        }

        private static void CropSectionRect(Editor editor, ObjectId cloud, Extents3d area) =>
            CropSectionCloud(editor, cloud, "_.POINTCLOUDCROP", cloud,
                "_non", new Point3d(area.MinPoint.X, area.MinPoint.Y, 0),
                "_non", new Point3d(area.MaxPoint.X, area.MaxPoint.Y, 0), "_Inside");

        private static void CropSectionCloud(Editor editor, ObjectId cloud, params object[] arguments)
        {
            int CropCount()
            {
                using var tr = cloud.Database.TransactionManager.StartOpenCloseTransaction();
                return ((PointCloudEx)tr.GetObject(cloud, OpenMode.ForRead)).getCroppingCount();
            }
            int previous = CropCount();
            editor.Command(arguments);
            if (CropCount() <= previous)
                throw new InvalidOperationException(Ui.Text("AutoCAD не применил границу подрезки. Прежний вид сохранён.", "AutoCAD could not apply the crop. The previous view was kept."));
        }

        private static List<(Point3d Start, Point3d End)> SectionAreaGuides(Extents3d? area)
        {
            var guides = new List<(Point3d Start, Point3d End)>();
            if (!area.HasValue) return guides;
            var a = area.Value.MinPoint;
            var b = area.Value.MaxPoint;
            var p = new Point3d(a.X, a.Y, 0);
            var q = new Point3d(b.X, a.Y, 0);
            var r = new Point3d(b.X, b.Y, 0);
            var s = new Point3d(a.X, b.Y, 0);
            guides.AddRange(new[] { (p, q), (q, r), (r, s), (s, p) });
            return guides;
        }

        private static bool ConfigureLineCut(Document doc, ObjectId source, Extents3d area)
        {
            var editor = doc.Editor;
            PlanSectionArea(editor, Matrix3d.Identity, area);
            var line = PickSectionLine(doc);
            if (!line.HasValue) return false;
            var (a, b) = line.Value;
            var start = new Point3d(a.X, a.Y, 0);
            var delta = new Vector3d(b.X - a.X, b.Y - a.Y, 0);
            if (delta.Length < 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nУкажи две разные точки линии в плане.", "\nPick two distinct points for the line in plan."));
                return false;
            }
            if (AlignSection(doc.Database, source) != null)
            {
                var axis = SectionLineAxis(delta.GetNormal());
                if (axis.HasValue)
                {
                    double width = axis.Value ? area.MaxPoint.Y - area.MinPoint.Y : area.MaxPoint.X - area.MinPoint.X;
                    var axialThickness = PromptSliceNumber(editor, Ui.Text("\nПолная толщина сечения в единицах DWG: ", "\nFull section thickness in drawing units: "),
                        Math.Max(width * 0.02, 1e-6), true);
                    return axialThickness.HasValue && CreateAxialSection(doc, source, area, axis.Value,
                        axis.Value ? a.Y / 2 + b.Y / 2 : a.X / 2 + b.X / 2, axialThickness.Value);
                }
            }
            var direction = new PromptKeywordOptions(Ui.Text("\nС какой стороны смотреть на сечение: ", "\nWhich side should the section be viewed from: "));
            AddRussianKeyword(direction.Keywords, "Line", "Спереди");
            AddRussianKeyword(direction.Keywords, "LineBack", "Сзади");
            direction.Keywords.Default = "Line";
            var chosen = editor.GetKeywords(direction);
            if (chosen.Status != PromptStatus.OK && chosen.Status != PromptStatus.None) return false;
            var side = (CutSide)Enum.Parse(typeof(CutSide), KeywordName(chosen, "Line"));
            double suggested = Math.Max((area.MaxPoint - area.MinPoint).Length * 0.02, 1e-6);
            var thickness = PromptSliceNumber(editor, Ui.Text("\nПолная толщина сечения в единицах DWG: ", "\nFull section thickness in drawing units: "), suggested, true);
            if (!thickness.HasValue) return false;
            var cut = new SavedCut(NewCutKey(), "", source, side, 0, thickness.Value, 0,
                area, start, delta.GetNormal());
            if (!ShowLineCut(doc, cut)) return false;
            SaveNewCut(doc, cut);
            return true;
        }

        private static (Point3d Start, Point3d End)? PickSectionLine(Document doc)
        {
            var editor = doc.Editor;
            var start = new PromptPointOptions(Ui.Text("\nНачало секущей линии в плане: ", "\nStart of the cutting line in plan: "));
            AddRussianKeyword(start.Keywords, "Select", "Выбрать");
            var first = editor.GetPoint(start);
            if (first.Status == PromptStatus.Keyword && KeywordName(first) == "Select")
            {
                var options = new PromptEntityOptions(Ui.Text("\nВыбери готовый отрезок: ", "\nSelect an existing line: "));
                options.SetRejectMessage(Ui.Text("\nНужен объект «Отрезок».", "\nSelect a Line entity."));
                options.AddAllowedClass(typeof(Line), true);
                var chosen = editor.GetEntity(options);
                if (chosen.Status != PromptStatus.OK) return null;
                using var tr = doc.Database.TransactionManager.StartOpenCloseTransaction();
                var line = (Line)tr.GetObject(chosen.ObjectId, OpenMode.ForRead);
                return (line.StartPoint, line.EndPoint);
            }
            if (first.Status != PromptStatus.OK) return null;
            var second = editor.GetPoint(new PromptPointOptions(Ui.Text("\nКонец секущей линии в плане: ", "\nEnd of the cutting line in plan: "))
                { UseBasePoint = true, BasePoint = first.Value });
            return second.Status == PromptStatus.OK ? (first.Value, second.Value) : null;
        }

        private static bool ShowLineCut(Document doc, SavedCut cut, bool keepView = false)
        {
            var editor = doc.Editor;
            var area = cut.Area.Value;
            if (AlignSection(doc.Database, cut.Cloud, cut.Reference) != null &&
                SectionLineAxis(cut.LineDirection) is bool horizontal)
            {
                var linePoint = cut.LineStart + Vector3d.ZAxis.CrossProduct(cut.LineDirection) * cut.Center;
                bool fromFront = cut.Side == CutSide.Line;
                bool positive = horizontal ? cut.LineDirection.X > 0 : cut.LineDirection.Y > 0;
                var side = horizontal ? (fromFront == positive ? CutSide.Top : CutSide.Bottom)
                    : (fromFront == positive ? CutSide.Right : CutSide.Left);
                return ShowFacadeCut(doc, cut with { Side = side, Center = horizontal ? linePoint.Y : linePoint.X }, keepView);
            }
            var up = Vector3d.ZAxis;
            var tangent = cut.LineDirection;
            var across = up.CrossProduct(tangent);
            var plan = Projection(cut.LineStart, tangent, across, up);
            var local = area;
            local.TransformBy(plan.Inverse());
            var band = SectionBand(editor, cut.Center, cut.Thickness, local.MinPoint.Y, local.MaxPoint.Y);
            if (!band.HasValue) return false;
            var (low, high) = band.Value;
            var strip = new Extents3d(new Point3d(local.MinPoint.X, low, local.MinPoint.Z),
                new Point3d(local.MaxPoint.X, high, local.MaxPoint.Z));
            var forward = cut.Side == CutSide.Line ? tangent : tangent.Negate();
            var toElevation = Projection(cut.LineStart, forward, up, forward.CrossProduct(up)).Inverse();
            var displayed = strip;
            displayed.TransformBy(toElevation * plan);
            double gap = Math.Max(area.MaxPoint.X - area.MinPoint.X, area.MaxPoint.Y - area.MinPoint.Y) * 0.12;
            var move = new Vector3d(area.MaxPoint.X + gap - displayed.MinPoint.X,
                area.MinPoint.Y - displayed.MinPoint.Y, -displayed.MaxPoint.Z - gap);
            var transform = Matrix3d.Displacement(move) * toElevation;
            displayed.TransformBy(Matrix3d.Displacement(move));
            var guides = SectionAreaGuides(area);
            foreach (double offset in new[] { low, cut.Center, high })
            {
                var origin = cut.LineStart + across * offset;
                var visible = ClipSectionLine(area, origin, tangent);
                if (visible.HasValue) guides.Add(visible.Value);
            }
            PlanSectionArea(editor, Matrix3d.Identity, area);
            return ShowWorkingProjection(doc, cut.Cloud, ObjectId.Null, area, area, transform, false, 0,
                area, false, guides, SideLayer, keepView, (ed, id) =>
                {
                    PlanSectionArea(ed, plan, strip);
                    CropSectionRect(ed, id, strip);
                }, displayed, cut.Key);
        }

        private static bool? SectionLineAxis(Vector3d unit)
        {
            const double tolerance = 0.0174524; // One degree from a world axis.
            if (Math.Abs(unit.Y) <= tolerance) return true;
            if (Math.Abs(unit.X) <= tolerance) return false;
            return null;
        }

        private static (Point3d Start, Point3d End)? ClipSectionLine(Extents3d area, Point3d origin, Vector3d direction)
        {
            double entry = double.NegativeInfinity, exit = double.PositiveInfinity;
            bool ClipAxis(double point, double delta, double min, double max)
            {
                if (Math.Abs(delta) < 1e-12) return point >= min && point <= max;
                double a = (min - point) / delta, b = (max - point) / delta;
                entry = Math.Max(entry, Math.Min(a, b));
                exit = Math.Min(exit, Math.Max(a, b));
                return exit > entry;
            }
            return ClipAxis(origin.X, direction.X, area.MinPoint.X, area.MaxPoint.X) &&
                ClipAxis(origin.Y, direction.Y, area.MinPoint.Y, area.MaxPoint.Y)
                ? (origin + direction * entry, origin + direction * exit) : null;
        }
    }
}
