using System;
using System.Collections.Generic;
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
        private static UnfoldZone DrawUnfoldZone(Database db, Transaction tr, BlockTableRecord model,
            int face, int number, UnfoldEdge edge, ZoneDraft zone, ObjectId cloud)
        {
            var border = MakeZoneBorder(zone, UnfoldPlan(edge, edge.Start.Z), UnfoldColors[(face - 1) % UnfoldColors.Length]);
            border.LayerId = GetLayer(db, tr, UnfoldZoneLayer, 4);
            int count = ((PointCloudEx)tr.GetObject(cloud, OpenMode.ForRead)).getCroppingCount();
            return new UnfoldZone(face, number, DrawUnfoldEntity(model, tr, border), cloud, zone.Depth, count);
        }

        private static bool IsUnfoldVisible(Transaction tr, ObjectId id) =>
            Exists(id) && ((Entity)tr.GetObject(id, OpenMode.ForRead)).Visible;

        private static void SetUnfoldVisible(Transaction tr, ObjectId id, bool visible)
        {
            if (Exists(id)) ((Entity)tr.GetObject(id, OpenMode.ForWrite)).Visible = visible;
        }

        [CommandMethod("FPUNFOLDZONE")]
        public void SetUnfoldZoneVisibility()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var faceNumber = editor.GetInteger(Ui.Text("\nНомер фасада: ", "\nFaçade number: "));
            if (faceNumber.Status != PromptStatus.OK) return;
            var zoneNumber = editor.GetInteger(Ui.Text("\nНомер зоны: ", "\nZone number: "));
            if (zoneNumber.Status != PromptStatus.OK) return;
            var show = editor.GetInteger(Ui.Text("\n1 — показать, 0 — скрыть: ", "\n1 to show, 0 to hide: "));
            if (show.Status != PromptStatus.OK) return;
            ChangeUnfoldVisibility(doc, (tr, layout) =>
            {
                var face = layout.Faces.Find(item => item.Number == faceNumber.Value);
                var zone = face?.Zones?.Find(item => item.Number == zoneNumber.Value);
                if (zone == null) return;
                bool visible = show.Value != 0;
                SetUnfoldVisible(tr, zone.Border, visible);
                SetUnfoldVisible(tr, zone.Cloud, visible && IsUnfoldVisible(tr, face.Base));
            });
        }

        [CommandMethod("FPUNFOLDADDZONE")]
        public void AddUnfoldZones()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var number = editor.GetInteger(Ui.Text("\nНомер фасада для добавления зон: ", "\nNumber of the façade to add zones to: "));
            if (number.Status != PromptStatus.OK) return;
            var db = doc.Database;
            UnfoldLayout layout;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                layout = ReadUnfold(db, tr);
            var face = layout?.Faces.Find(item => item.Number == number.Value);
            if (face == null) return;
            if (face.Curved)
            {
                editor.WriteMessage(Ui.Text("\nВвод зон доступен для прямых фасадов.", "\nZones can be added to straight façades."));
                return;
            }
            if (face.Edge == null || !Exists(layout.Source))
            {
                editor.WriteMessage(Ui.Text("\nДля добавления зон нужна развёртка, созданная из контура с новой сборкой.", "\nAdding zones requires an unfolding created from a footprint with the current build."));
                return;
            }
            using var view = editor.GetCurrentView();
            var ucs = editor.CurrentUserCoordinateSystem;
            var follow = Acad.GetSystemVariable("UCSFOLLOW");
            var newClouds = new List<ObjectId>();
            bool complete = false;
            try
            {
                Acad.SetSystemVariable("UCSFOLLOW", 0);
                List<ZoneDraft> zones;
                using (var draft = new UnfoldDraftPreview()) zones = PickFaceZones(editor, face.Edge, draft);
                if (zones == null || zones.Count == 0) return;
                foreach (var zone in zones)
                    newClouds.Add(CreateUnfoldFront(doc, layout.Source, face.Edge, zone,
                        face.Start, layout.Datum, layout.WorldDatum));
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
                    if (dict.Contains(UnfoldAuxKey))
                    {
                        ClearUnfoldAux(tr, dict);
                    }
                    var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
                    var parts = new List<UnfoldZone>(face.Zones);
                    int nextNumber = parts.Select(z => z.Number).DefaultIfEmpty().Max() + 1;
                    bool visible = IsUnfoldVisible(tr, face.Base);
                    for (int i = 0; i < zones.Count; i++)
                    {
                        int zoneNumber = nextNumber++;
                        parts.Add(DrawUnfoldZone(db, tr, model, face.Number, zoneNumber, face.Edge, zones[i], newClouds[i]));
                        RememberUnfoldFrontOrigin(tr, newClouds[i], face.Base, zoneNumber);
                        SetUnfoldVisible(tr, newClouds[i], visible);
                    }
                    layout.Faces[layout.Faces.IndexOf(face)] = face with { Zones = parts };
                    layout = layout with { Depth = Math.Max(layout.Depth, zones.Max(zone => zone.Depth)) };
                    if (layout.Spaced) layout = MoveUnfoldFaces(db, tr, layout, layout.Spacing, true);
                    WriteUnfold(db, tr, layout);
                    tr.Commit();
                }
                complete = true;
                ZoomUnfoldStrip(db, editor, layout);
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) when (ex.ErrorStatus == ErrorStatus.UserBreak) { }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) { editor.WriteMessage(Ui.Text("\nНе удалось добавить зону. AutoCAD: ", "\nCould not add the zone. AutoCAD: ") + ex.ErrorStatus); }
            catch (InvalidOperationException ex) { editor.WriteMessage("\n" + ex.Message); }
            finally
            {
                if (!complete)
                {
                    using var tr = db.TransactionManager.StartTransaction();
                    foreach (var id in newClouds)
                        if (Exists(id)) tr.GetObject(id, OpenMode.ForWrite).Erase();
                    tr.Commit();
                    editor.CurrentUserCoordinateSystem = ucs;
                    editor.SetCurrentView(view);
                }
                Acad.SetSystemVariable("UCSFOLLOW", follow);
            }
        }

        [CommandMethod("FPUNFOLDGAP")]
        public void SetUnfoldSpacing()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var mode = editor.GetString(Ui.Text("\nЗазор [Set/On/Off]: ", "\nGap [Set/On/Off]: "));
            if (mode.Status != PromptStatus.OK) return;
            string action = mode.StringResult.ToUpperInvariant();
            var db = doc.Database;
            try
            {
                using var tr = db.TransactionManager.StartTransaction();
                var layout = ReadUnfold(db, tr);
                if (layout == null) return;
                double spacing = layout.Spacing;
                if (action == "SET" || (action == "ON" && spacing == 0))
                {
                    var result = PromptSliceNumber(editor, Ui.Text("\nРасстояние между фасадами в единицах DWG: ", "\nGap between façades in drawing units: "), spacing, false);
                    if (!result.HasValue || result.Value < 0) return;
                    spacing = result.Value;
                }
                else if (action != "ON" && action != "OFF") return;
                bool spaced = action != "OFF" && spacing > 0;
                bool reposition = spaced || layout.Spaced;
                if (reposition)
                {
                    var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
                    if (dict.Contains(UnfoldAuxKey))
                    {
                        ClearUnfoldAux(tr, dict);
                    }
                    layout = MoveUnfoldFaces(db, tr, layout, spacing, spaced);
                }
                WriteUnfold(db, tr, layout with { Spaced = spaced, Spacing = spacing });
                tr.Commit();
                editor.Regen();
                if (reposition)
                    ZoomUnfoldStrip(db, editor, layout);
                editor.WriteMessage(spaced ? Ui.Text($"\nЗазор между зонами фасадов: {spacing:G12} ед. DWG.", $"\nGap between façade zones: {spacing:G12} drawing units.")
                    : Ui.Text("\nФасады состыкованы по контуру.", "\nFaçades are joined along the footprint."));
            }
            catch (InvalidOperationException ex) { editor.WriteMessage("\n" + ex.Message); }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) { editor.WriteMessage(Ui.Text("\nЗазор не изменён. AutoCAD: ", "\nGap unchanged. AutoCAD: ") + ex.ErrorStatus); }
        }

        private static UnfoldLayout MoveUnfoldFaces(Database db, Transaction tr, UnfoldLayout layout, double spacing, bool spaced)
        {
            var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
            var guides = GetLayer(db, tr, UnfoldGuideLayer, 4);
            var oldGuides = new Dictionary<double, ObjectId>();
            var datumId = layout.DatumGuide;
            if (!Exists(datumId))
            {
                foreach (ObjectId id in model)
                {
                    if (id.ObjectClass.DxfName != "LINE") continue;
                    var line = (Line)tr.GetObject(id, OpenMode.ForRead);
                    if (line.LayerId == guides && Math.Abs(line.StartPoint.Y - layout.Low) < 1e-8 &&
                        Math.Abs(line.EndPoint.Y - layout.High) < 1e-8 &&
                        Math.Abs(line.EndPoint.X - line.StartPoint.X) < 1e-8)
                        oldGuides[line.StartPoint.X] = id;
                    if (line.Layer == UnfoldDatumLayer && Math.Abs(line.StartPoint.Y - layout.Datum) < 1e-8 &&
                        line.StartPoint.X <= layout.Left && line.EndPoint.X >= layout.Right)
                        datumId = id;
                }
            }
            double previousExtent = layout.Left;
            double right = layout.Left;
            for (int i = 0; i < layout.Faces.Count; i++)
            {
                var face = layout.Faces[i];
                var startId = face.StartGuide;
                var endId = face.EndGuide;
                var bounds = GetUnfoldFrontBounds(tr, layout, face, includeHidden: true);
                double start = i == 0 ? layout.Left : previousExtent + (spaced ? spacing + face.Start - bounds.MinPoint.X : 0);
                right = start + face.Length;
                previousExtent = spaced ? start + bounds.MaxPoint.X - face.Start : right;
                if (!double.IsFinite(previousExtent)) throw new InvalidOperationException(Ui.Text("Слишком большой зазор для этой развёртки.", "The gap is too large for this unfolding."));
                var delta = new Vector3d(start - face.Start, 0, 0);
                var offset = Matrix3d.Displacement(delta);
                bool last = i == layout.Faces.Count - 1;
                if (!Exists(startId) && oldGuides.TryGetValue(face.Start, out var savedStart)) startId = savedStart;
                if (!Exists(endId) && last && oldGuides.TryGetValue(layout.Right, out var savedEnd)) endId = savedEnd;
                if (!Exists(startId)) startId = DrawUnfoldBoundary(model, tr, guides, face.Start, layout);
                if (!Exists(endId)) endId = DrawUnfoldBoundary(model, tr, guides, face.Start + face.Length, layout);
                foreach (var id in face.CloudParts.Concat(new[] { face.Base, face.Label, startId, endId }))
                {
                    if (!Exists(id) || delta.X == 0) continue;
                    var entity = (Entity)tr.GetObject(id, OpenMode.ForWrite);
                    if (entity is PointCloudEx cloud)
                    {
                        cloud.Location += delta;
                    }
                    else entity.TransformBy(offset);
                }
                SetUnfoldVisible(tr, endId, spaced || last);
                layout.Faces[i] = face with { Start = start, StartGuide = startId, EndGuide = endId };
            }
            if (Exists(datumId))
            {
                var line = (Line)tr.GetObject(datumId, OpenMode.ForWrite);
                line.EndPoint += new Vector3d(right - layout.Right, 0, 0);
            }
            else
            {
                datumId = DrawUnfoldEntity(model, tr, new Line(new Point3d(layout.Left, layout.Datum, 0),
                    new Point3d(right, layout.Datum, 0)) { LayerId = GetLayer(db, tr, UnfoldDatumLayer, 1) });
            }
            return layout with { Right = right, DatumGuide = datumId };
        }
    }
}
