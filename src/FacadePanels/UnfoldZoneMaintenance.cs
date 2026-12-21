using System;
using System.Collections.Generic;
using System.Linq;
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
        private const string UnfoldMasksKey = "FP_UNFOLD_OVERLAP";
        private sealed record PlannedUnfoldZone(UnfoldFace Face, UnfoldZone Zone, ZoneDraft Draft,
            Matrix3d SourcePlan, bool Enabled);

        private static void ChangeUnfoldVisibility(Document doc, Action<Transaction, UnfoldLayout> change)
        {
            var db = doc.Database;
            try
            {
                bool oldZones;
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    var layout = ReadUnfold(db, tr);
                    oldZones = layout != null && Exists(layout.Source) && layout.Faces.Any(face =>
                        face.Zones?.Any(zone => zone.BaseCropCount == 0 && Exists(zone.Border) && Exists(zone.Cloud)) == true);
                }
                if (oldZones) RefreshUnfoldZones(doc, onlyOld: true);
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var layout = ReadUnfold(db, tr);
                    if (layout == null) return;
                    change(tr, layout);
                    SyncUnfoldAuxVisibility(db, tr);
                    tr.Commit();
                }
                RemoveOldUnfoldMasks(db);
                doc.Editor.Regen();
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                doc.Editor.WriteMessage(Ui.Text("\nВидимость фасадов не изменена. AutoCAD: ", "\nFaçade visibility unchanged. AutoCAD: ") + ex.ErrorStatus);
            }
            catch (InvalidOperationException ex) { doc.Editor.WriteMessage("\n" + ex.Message); }
        }

        private static List<PlannedUnfoldZone> ReadZoneDrafts(Transaction tr, UnfoldLayout layout, bool repair = false)
        {
            var result = new List<PlannedUnfoldZone>();
            foreach (var face in layout.Faces)
            {
                if (face.Edge == null || face.Curved || face.Zones == null) continue;
                var plan = UnfoldPlan(face.Edge, layout.WorldDatum);
                var inverse = plan.Inverse();
                foreach (var zone in face.Zones)
                {
                    if ((!repair && !Exists(zone.Cloud)) || !Exists(zone.Border) ||
                        tr.GetObject(zone.Border, OpenMode.ForRead) is not Polyline border) continue;
                    var points = Enumerable.Range(0, border.NumberOfVertices)
                        .Select(i => border.GetPoint3dAt(i).TransformBy(inverse))
                        .Select(p => new Point3d(p.X, p.Y, 0)).ToList();
                    if (points.Count < 3) continue;
                    bool rect = points.Count == 4 && Enumerable.Range(0, 4).All(i =>
                    {
                        var d = points[i] - points[(i + 1) % 4];
                        return Math.Abs(d.X) < 1e-8 || Math.Abs(d.Y) < 1e-8;
                    });
                    result.Add(new PlannedUnfoldZone(face, zone, new ZoneDraft(points, rect), plan,
                        border.Visible && IsUnfoldVisible(tr, face.Base)));
                }
            }
            return result;
        }

        private static int OldMaskCount(Transaction tr, PointCloudEx cloud)
        {
            var values = ReadSectionLink(tr, cloud, UnfoldMasksKey);
            if (values.Length == 0) return 0;
            return (short)values[0].Value == 1 ? values.Length - 1 : (int)values[1].Value;
        }

        private static void ClearOldMaskRecord(Transaction tr, PointCloudEx cloud)
        {
            if (cloud.ExtensionDictionary.IsNull) return;
            var dict = (DBDictionary)tr.GetObject(cloud.ExtensionDictionary, OpenMode.ForRead);
            if (dict.Contains(UnfoldMasksKey)) tr.GetObject(dict.GetAt(UnfoldMasksKey), OpenMode.ForWrite).Erase();
        }

        private static void RemoveOldUnfoldMasks(Database db)
        {
            using var tr = db.TransactionManager.StartTransaction();
            var layout = ReadUnfold(db, tr);
            if (layout == null) return;
            foreach (var face in layout.Faces)
            {
                if (face.Zones == null) continue;
                foreach (var zone in face.Zones)
                {
                    if (zone.BaseCropCount <= 0 || !Exists(zone.Cloud)) continue;
                    var cloud = (PointCloudEx)tr.GetObject(zone.Cloud, OpenMode.ForRead);
                    int count = OldMaskCount(tr, cloud);
                    if (count == 0 || cloud.getCroppingCount() != zone.BaseCropCount + count) continue;
                    cloud.UpgradeOpen();
                    for (int i = 0; i < count; i++)
                        if (!cloud.removeLastCropping()) return;
                    ClearOldMaskRecord(tr, cloud);
                }
            }
            tr.Commit();
        }

        private static bool BeginUnfoldCropChange(Database db, ObjectId id, int prefix, int remove)
        {
            using var tr = db.TransactionManager.StartTransaction();
            var cloud = (PointCloudEx)tr.GetObject(id, OpenMode.ForWrite);
            if (cloud.getCroppingCount() != prefix + remove) return false;
            for (int i = 0; i < remove; i++)
                if (!cloud.removeLastCropping()) return false;
            ClearOldMaskRecord(tr, cloud);
            tr.Commit();
            return true;
        }

        private static void ClearAuxiliaryViewsForZoneRefresh(Database db)
        {
            using var tr = db.TransactionManager.StartTransaction();
            var root = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            if (root.Contains(UnfoldAuxKey))
            {
                ClearUnfoldAux(tr, root);
            }
            tr.Commit();
        }

        [CommandMethod("FPUNFOLDREFRESHZONES")]
        public void RefreshUnfoldZones() => RefreshUnfoldZones(Acad.DocumentManager.MdiActiveDocument, onlyOld: false);

        private static void RefreshUnfoldZones(Document doc, bool onlyOld)
        {
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var db = doc.Database;
            UnfoldLayout layout;
            List<PlannedUnfoldZone> zones;
            int sourceCropCount;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                layout = ReadUnfold(db, tr);
                if (layout == null || !Exists(layout.Source)) return;
                zones = ReadZoneDrafts(tr, layout);
                var source = (PointCloudEx)tr.GetObject(layout.Source, OpenMode.ForRead);
                sourceCropCount = source.ShowCropped ? source.getCroppingCount() : 0;
            }
            if (onlyOld) zones.RemoveAll(zone => zone.Zone.BaseCropCount != 0);
            if (zones.Count == 0) return;
            using var view = editor.GetCurrentView();
            var ucs = editor.CurrentUserCoordinateSystem;
            var follow = Acad.GetSystemVariable("UCSFOLLOW");
            try
            {
                Acad.SetSystemVariable("UCSFOLLOW", 0);
                ClearAuxiliaryViewsForZoneRefresh(db);
                foreach (var zone in zones)
                {
                    int count, maskCount;
                    using (var read = db.TransactionManager.StartOpenCloseTransaction())
                    {
                        var cloud = (PointCloudEx)read.GetObject(zone.Zone.Cloud, OpenMode.ForRead);
                        maskCount = OldMaskCount(read, cloud);
                        count = cloud.getCroppingCount();
                    }
                    int prefix = zone.Zone.BaseCropCount > 0 ? zone.Zone.BaseCropCount - 1 : sourceCropCount;
                    int removed = zone.Zone.BaseCropCount > 0 ? maskCount + 1 : zone.Draft.Rectangle ? 1 : 2;
                    if (count != prefix + removed)
                    {
                        editor.WriteMessage(Ui.Text($"\nПропущена зона {zone.Zone.Number} фасада {zone.Face.Number}: изменена ручная подрезка.", $"\nSkipped façade {zone.Face.Number}, zone {zone.Zone.Number}: its crop was changed manually."));
                        continue;
                    }
                    bool show = false;
                    var frame = UnfoldFrontTransform(zone.Face.Edge, zone.Face.Start, layout.Datum, layout.WorldDatum) * zone.SourcePlan;
                    SetUnfoldCropView(editor, frame, zone.Draft.Bounds);
                    if (!BeginUnfoldCropChange(db, zone.Zone.Cloud, prefix, removed)) continue;
                    SetZoneVisibleForCrop(db, zone.Zone.Cloud, true);
                    try
                    {
                        CropUnfoldZone(editor, zone.Zone.Cloud, zone.Draft);
                        using var tr = db.TransactionManager.StartTransaction();
                        zone.Face.Zones[zone.Face.Zones.IndexOf(zone.Zone)] = zone.Zone with
                        { BaseCropCount = prefix + 1 };
                        RememberUnfoldFrontOrigin(tr, zone.Zone.Cloud, zone.Face.Base, zone.Zone.Number);
                        WriteUnfold(db, tr, layout);
                        tr.Commit();
                        show = zone.Enabled;
                    }
                    finally { SetZoneVisibleForCrop(db, zone.Zone.Cloud, show); }
                }
                RemoveOldUnfoldMasks(db);
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) when (ex.ErrorStatus == ErrorStatus.UserBreak) { }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) { editor.WriteMessage(Ui.Text("\nЗоны не обновлены. AutoCAD: ", "\nZones not updated. AutoCAD: ") + ex.ErrorStatus); }
            catch (InvalidOperationException ex) { editor.WriteMessage("\n" + ex.Message); }
            finally
            {
                editor.CurrentUserCoordinateSystem = ucs;
                editor.SetCurrentView(view);
                Acad.SetSystemVariable("UCSFOLLOW", follow);
                editor.Regen();
            }
        }

        private static void SetZoneVisibleForCrop(Database db, ObjectId cloud, bool visible)
        {
            using var tr = db.TransactionManager.StartTransaction();
            SetUnfoldVisible(tr, cloud, visible);
            tr.Commit();
        }
    }
}
