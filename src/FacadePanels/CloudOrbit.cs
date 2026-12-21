using System;
using System.Runtime.CompilerServices;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private sealed record OrbitCenter(Point3d WorldPoint);
        private static readonly ConditionalWeakTable<Document, OrbitCenter> orbitCenters = new();

        [CommandMethod("FPORBIT")]
        public void OrbitCloud()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            orbitCenters.TryGetValue(doc, out var saved);
            var mode = new PromptKeywordOptions(Ui.Text("\nЦентр орбиты", "\nOrbit center")) { AllowNone = true };
            AddRussianKeyword(mode.Keywords, "Point", "Точка");
            if (saved != null) AddRussianKeyword(mode.Keywords, "Repeat", "Повторить");
            AddRussianKeyword(mode.Keywords, "Standard", "Обычная");
            mode.Keywords.Default = "Point";
            var answer = editor.GetKeywords(mode);
            if (answer.Status != PromptStatus.OK && answer.Status != PromptStatus.None) return;
            string action = KeywordName(answer, "Point");
            if (action == "Standard")
            {
                orbitCenters.Remove(doc);
                doc.SendStringToExecute("_.3DORBIT\n", true, false, false);
                return;
            }

            Point3d? point = action == "Repeat" ? saved?.WorldPoint : PickCloudOrbitPoint(editor);
            if (!point.HasValue) return;
            orbitCenters.Remove(doc);
            orbitCenters.Add(doc, new OrbitCenter(point.Value));
            var center = point.Value;
            string command = FormattableString.Invariant($"_.3DORBITCTR _non *{center.X:R},{center.Y:R},{center.Z:R}\n");
            doc.SendStringToExecute(command, true, false, false);
        }

        private static Point3d? PickCloudOrbitPoint(Editor editor)
        {
            const short cloudNodeSnap = 128;
            var oldSnap = Acad.GetSystemVariable("OSMODE");
            var oldSnapZ = Acad.GetSystemVariable("OSNAPZ");
            var old3dSnap = Acad.GetSystemVariable("3DOSMODE");
            Point3d? snapped = null;
            Point3d computed = default;
            void MonitorSnap(object _, PointMonitorEventArgs args)
            {
                snapped = null;
                var context = args.Context;
                if (!context.PointComputed || (context.History & PointHistoryBits.ObjectSnapped) == 0) return;
                snapped = context.ObjectSnappedPoint;
                computed = context.ComputedPoint;
            }

            try
            {
                Acad.SetSystemVariable("OSMODE", 0);
                Acad.SetSystemVariable("OSNAPZ", 0);
                Acad.SetSystemVariable("3DOSMODE", cloudNodeSnap);
                editor.PointMonitor += MonitorSnap;
                while (true)
                {
                    snapped = null;
                    var pick = editor.GetPoint(Ui.Text("\nНаведи курсор на облако и щёлкни, когда появится привязка узла: ",
                        "\nHover over the cloud and click when a node snap appears: "));
                    if (pick.Status != PromptStatus.OK) return null;

                    var ucs = editor.CurrentUserCoordinateSystem;
                    var world = pick.Value.TransformBy(ucs);
                    using var view = editor.GetCurrentView();
                    double tolerance = Math.Max(1e-8, view.Height * 1e-6);
                    if (snapped.HasValue && world.DistanceTo(computed) <= tolerance) return snapped.Value;
                    try
                    {
                        return editor.Snap("_pnod", pick.Value).TransformBy(ucs);
                    }
                    catch (Autodesk.AutoCAD.Runtime.Exception)
                    {
                        editor.WriteMessage(Ui.Text("\nТочка облака не найдена. Приблизь участок или нажми Esc.",
                            "\nNo cloud node found. Zoom in on the area or press Esc."));
                    }
                }
            }
            finally
            {
                editor.PointMonitor -= MonitorSnap;
                Acad.SetSystemVariable("3DOSMODE", old3dSnap);
                Acad.SetSystemVariable("OSNAPZ", oldSnapZ);
                Acad.SetSystemVariable("OSMODE", oldSnap);
            }
        }
    }
}
