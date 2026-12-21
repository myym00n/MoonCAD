using System;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using CadException = Autodesk.AutoCAD.Runtime.Exception;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string LinkedCopyLayer = "FP-Копия облака";

        [CommandMethod("FPCOPYAXIS", CommandFlags.UsePickSet)]
        public void CopyCloudAlongAxis()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var sourceId = FindCloud(editor);
            if (sourceId.IsNull) return;

            var options = new PromptKeywordOptions(Ui.Text("\nКуда поставить копию по осям текущей ПСК: ", "\nWhere should the copy go along the current UCS axes: "));
            AddRussianKeyword(options.Keywords, "Left", "Слева");
            AddRussianKeyword(options.Keywords, "Right", "Справа");
            AddRussianKeyword(options.Keywords, "Up", "Выше");
            AddRussianKeyword(options.Keywords, "Down", "Ниже");
            options.Keywords.Default = "Right";
            var picked = editor.GetKeywords(options);
            if (picked.Status != PromptStatus.OK && picked.Status != PromptStatus.None) return;
            string direction = KeywordName(picked, "Right");
            bool horizontal = direction == "Left" || direction == "Right";
            int sign = direction == "Left" || direction == "Down" ? -1 : 1;

            var ucs = editor.CurrentUserCoordinateSystem;
            Extents3d bounds;
            using (var tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
                bounds = ((PointCloudEx)tr.GetObject(sourceId, OpenMode.ForRead)).GeometricExtents;
            bounds.TransformBy(ucs.Inverse());
            var center = bounds.MinPoint + (bounds.MaxPoint - bounds.MinPoint) / 2;
            double span = horizontal ? bounds.MaxPoint.X - bounds.MinPoint.X : bounds.MaxPoint.Y - bounds.MinPoint.Y;
            double size = (bounds.MaxPoint - bounds.MinPoint).Length;
            double suggested = sign * (span + Math.Max(size * 0.1, 1e-6));
            double? offset = PickCloudCopyOffset(editor, center, horizontal, sign, suggested);
            if (!offset.HasValue) return;

            var local = horizontal ? new Vector3d(offset.Value, 0, 0) : new Vector3d(0, offset.Value, 0);
            var reference = AlignSection(doc.Database, sourceId);
            if (PlaceCloudCopy(doc.Database, sourceId, local.TransformBy(ucs), editor, reference?.Front ?? ObjectId.Null))
                editor.WriteMessage(horizontal
                    ? Ui.Text("\nКопия размещена по X. Координаты Y и Z в текущей ПСК совпадают с исходным облаком.", "\nCopy moved along X. Its UCS Y and Z coordinates match the source cloud.")
                    : Ui.Text("\nКопия размещена по Y. Координаты X и Z в текущей ПСК совпадают с исходным облаком.", "\nCopy moved along Y. Its UCS X and Z coordinates match the source cloud."));
        }

        private static double? PickCloudCopyOffset(Editor editor, Point3d center, bool horizontal, int sign, double suggested)
        {
            var options = new PromptPointOptions(horizontal
                ? Ui.Text("\nУкажи X центра копии щелчком <рядом с исходным облаком>: ", "\nClick the X coordinate of the copy center <beside the source cloud>: ")
                : Ui.Text("\nУкажи Y центра копии щелчком <рядом с исходным облаком>: ", "\nClick the Y coordinate of the copy center <beside the source cloud>: "))
                { AllowNone = true, BasePoint = center, UseBasePoint = true };
            while (true)
            {
                var pick = editor.GetPoint(options);
                if (pick.Status == PromptStatus.None) return suggested;
                if (pick.Status != PromptStatus.OK) return null;
                double offset = horizontal ? pick.Value.X - center.X : pick.Value.Y - center.Y;
                if (offset * sign > 1e-8) return offset;
                editor.WriteMessage(Ui.Text("\nУкажи точку с выбранной стороны от центра исходного облака.", "\nPick a point on the requested side of the source cloud center."));
            }
        }

        private static bool PlaceCloudCopy(Database db, ObjectId sourceId, Vector3d delta, Editor editor, ObjectId front)
        {
            try
            {
                using var tr = db.TransactionManager.StartTransaction();
                var layerId = GetLayer(db, tr, LinkedCopyLayer, 7);
                var layer = (LayerTableRecord)tr.GetObject(layerId, OpenMode.ForRead);
                if (layer.IsOff || layer.IsFrozen || layer.IsLocked)
                {
                    editor.WriteMessage(Ui.Text("\nВключи, разморозь и разблокируй слой «FP-Копия облака».", "\nTurn on, thaw and unlock the point-cloud copy layer «FP-Копия облака»."));
                    return false;
                }
                var copy = CloneCloud(db, tr, sourceId);
                copy.LayerId = layerId;
                ForgetRelatedViews(tr, copy);
                RememberSectionCopy(tr, copy, front);
                if (!copy.TransformBy(Matrix3d.Displacement(delta)))
                {
                    editor.WriteMessage(Ui.Text("\nAutoCAD не смог переместить копию облака.", "\nAutoCAD could not move the cloud copy."));
                    return false;
                }
                tr.Commit();
                return true;
            }
            catch (CadException ex)
            {
                editor.WriteMessage(Ui.Text("\nКопия не создана. AutoCAD: ", "\nCopy not created. AutoCAD: ") + ex.ErrorStatus);
                return false;
            }
        }

    }
}
