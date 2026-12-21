using System;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string SectionReferenceKey = "FP_SECTION_REFERENCE";
        private const string UnfoldFrontOriginKey = "FP_UNFOLD_FRONT_ORIGIN";

        private sealed record SectionAlignment(ObjectId Front, Extents3d Bounds, Vector3d ToFront, UnfoldLayout Layout);

        private static void RememberUnfoldFrontOrigin(Transaction tr, ObjectId cloud, ObjectId baseline, int zone)
        {
            var entity = (PointCloudEx)tr.GetObject(cloud, OpenMode.ForWrite);
            if (entity.ExtensionDictionary.IsNull) entity.CreateExtensionDictionary();
            var dict = (DBDictionary)tr.GetObject(entity.ExtensionDictionary, OpenMode.ForWrite);
            SetCutRecord(tr, dict, UnfoldFrontOriginKey, new TypedValue((int)DxfCode.SoftPointerId, baseline),
                new TypedValue((int)DxfCode.Int32, zone));
        }

        private static TypedValue[] ReadSectionLink(Transaction tr, PointCloudEx cloud, string key)
        {
            if (cloud.ExtensionDictionary.IsNull) return Array.Empty<TypedValue>();
            var dict = (DBDictionary)tr.GetObject(cloud.ExtensionDictionary, OpenMode.ForRead);
            if (!dict.Contains(key)) return Array.Empty<TypedValue>();
            using var data = ((Xrecord)tr.GetObject(dict.GetAt(key), OpenMode.ForRead)).Data;
            return data.AsArray();
        }

        private static SectionAlignment AlignSection(Database db, ObjectId source, ObjectId chosen = default)
        {
            using var tr = db.TransactionManager.StartOpenCloseTransaction();
            var layout = ReadUnfold(db, tr);
            var cloud = (PointCloudEx)tr.GetObject(source, OpenMode.ForRead);
            ObjectId front = Exists(chosen) ? chosen : ObjectId.Null;
            if (front.IsNull)
            {
                var link = ReadSectionLink(tr, cloud, SectionReferenceKey);
                if (link.Length > 0 && link[0].Value is ObjectId linked && Exists(linked)) front = linked;
            }
            if (front.IsNull && layout != null)
            {
                var origin = ReadSectionLink(tr, cloud, UnfoldFrontOriginKey);
                if (origin.Length >= 2 && origin[0].Value is ObjectId baseline)
                {
                    var face = layout.Faces.Find(candidate => candidate.Base == baseline);
                    var zone = face?.Zones?.Find(candidate => candidate.Number == (int)origin[1].Value);
                    if (zone != null && Exists(zone.Cloud)) front = zone.Cloud;
                }
            }
            if (front.IsNull && cloud.Layer == FrontLayer) front = source;
            if (front.IsNull) return null;
            var primary = (PointCloudEx)tr.GetObject(front, OpenMode.ForRead);
            var originalFace = layout?.Faces.Find(face => face.CloudParts.Contains(front));
            var bounds = originalFace == null ? primary.GeometricExtents : GetUnfoldFrontBounds(tr, layout, originalFace);
            return new SectionAlignment(front, bounds, primary.Location - cloud.Location, originalFace == null ? null : layout);
        }

        private static void RememberSectionCopy(Transaction tr, PointCloudEx copy, ObjectId front)
        {
            if (!Exists(front)) return;
            if (copy.ExtensionDictionary.IsNull) copy.CreateExtensionDictionary();
            var dict = (DBDictionary)tr.GetObject(copy.ExtensionDictionary, OpenMode.ForWrite);
            SetCutRecord(tr, dict, SectionReferenceKey, new TypedValue((int)DxfCode.SoftPointerId, front));
        }

        private static (ObjectId Front, double Shift)? PickAlignedSectionPlacement(Document doc, ObjectId source,
            Extents3d bounds, CutSide side, double low, double high, ObjectId front = default)
        {
            var editor = doc.Editor;
            bool plan = side == CutSide.Top || side == CutSide.Bottom;
            while (true)
            {
                var reference = AlignSection(doc.Database, source, front);
                var (crop, transform) = SectionGeometry(bounds, side, low, high, reference);
                crop.TransformBy(transform);
                FrameAuxiliaryPlacement(editor, reference?.Bounds ?? bounds, crop);
                var options = new PromptPointOptions(plan
                    ? Ui.Text("\nУкажи место выше или ниже фасада [ОсновнойФасад] <Enter — автоматически>: ", "\nPick a position above or below the façade [Reference] <Enter for automatic placement>: ")
                    : Ui.Text("\nУкажи место слева или справа от фасада [ОсновнойФасад] <Enter — автоматически>: ", "\nPick a position to the left or right of the façade [Reference] <Enter for automatic placement>: "))
                    { AllowNone = true, AppendKeywordsToMessage = false };
                AddRussianKeyword(options.Keywords, "Reference", "ОсновнойФасад");
                var picked = editor.GetPoint(options);
                if (picked.Status == PromptStatus.Keyword && KeywordName(picked) == "Reference")
                {
                    front = PickFrontView(doc);
                    if (front.IsNull) return null;
                    continue;
                }
                if (picked.Status == PromptStatus.None) return (reference?.Front ?? ObjectId.Null, 0);
                if (picked.Status != PromptStatus.OK) return null;
                double offset = (plan ? picked.Value.Y : picked.Value.X) - AxisCenter(crop, plan);
                return (reference?.Front ?? ObjectId.Null, offset);
            }
        }
    }
}
