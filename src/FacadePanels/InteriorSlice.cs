using System;
using System.Collections.Generic;
using System.Globalization;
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
        private const string InteriorSliceLayer = "FP-Срез интерьера";
        private const string InteriorSliceKey = "FACADE_PANELS_INTERIOR_SLICE";
        private sealed class SliceRange
        {
            public double XMin, XMax, YMin, YMax, ZMin, ZMax, Height, Thickness;
            public Extents3d? Area;
        }

        [CommandMethod("FPSLICE", CommandFlags.UsePickSet)]
        public void SetInteriorSlice() => StartSection(SectionMode.Level);

        private static bool ConfigureInteriorSlice(Document doc, ObjectId sourceId, Extents3d scope)
        {
            var editor = doc.Editor;
            var area = ReadInteriorSliceRange(doc.Database, sourceId, scope);
            if (area == null)
            {
                editor.WriteMessage(Ui.Text("\nВ облаке нет диапазона высот для среза.", "\nThe cloud has no elevation range for this slice."));
                return false;
            }
            double? height = PromptSliceNumber(editor,
                Ui.Text($"\nВысота центра среза в МСК [{area.ZMin:G10} … {area.ZMax:G10}]: ", $"\nSlice center elevation in WCS [{area.ZMin:G10} … {area.ZMax:G10}]: "), area.Height, false);
            if (!height.HasValue) return false;
            double? thickness = PromptSliceNumber(editor, Ui.Text("\nПолная толщина среза в единицах DWG: ", "\nFull slice thickness in drawing units: "), area.Thickness, true);
            if (!thickness.HasValue) return false;
            area.Height = height.Value;
            area.Thickness = thickness.Value;
            var cut = FindLevelCut(doc.Database, sourceId, area.Height, area.Thickness, scope) ??
                new SavedCut(NewCutKey(), "", sourceId, CutSide.Level, area.Height, area.Thickness, 0, scope);
            if (!ApplyInteriorSlice(doc, sourceId, area, cut.Key)) return false;
            if (cut.Name.Length == 0) SaveNewCut(doc, cut);
            return true;
        }

        private static bool ApplyInteriorSlice(Document doc, ObjectId sourceId, SliceRange area, string key, bool keepView = false)
        {
            var band = SectionBand(doc.Editor, area.Height, area.Thickness, area.ZMin, area.ZMax);
            return band.HasValue && DisplayInteriorSlice(doc, sourceId, area, band.Value.Low, band.Value.High, key, keepView);
        }

        private static SliceRange ReadInteriorSliceRange(Database db, ObjectId sourceId, Extents3d? scope = null)
        {
            double defaultHeight;
            double defaultThickness;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var source = (PointCloudEx)tr.GetObject(sourceId, OpenMode.ForRead);
                var bounds = scope ?? source.GeometricExtents;
                double heightRange = bounds.MaxPoint.Z - bounds.MinPoint.Z;
                if (heightRange <= 1e-8) return null;
                defaultHeight = bounds.MinPoint.Z + heightRange / 2;
                defaultThickness = heightRange * 0.02;
                var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                if (dict.Contains(InteriorSliceKey))
                    using (var data = ((Xrecord)tr.GetObject(dict.GetAt(InteriorSliceKey), OpenMode.ForRead)).Data)
                    {
                        var values = data.AsArray();
                        if (values[0].Value is ObjectId id && id == sourceId)
                        {
                            defaultHeight = (double)values[1].Value;
                            defaultThickness = (double)values[2].Value;
                        }
                    }
                return new SliceRange
                {
                    XMin = bounds.MinPoint.X, XMax = bounds.MaxPoint.X,
                    YMin = bounds.MinPoint.Y, YMax = bounds.MaxPoint.Y,
                    ZMin = bounds.MinPoint.Z, ZMax = bounds.MaxPoint.Z,
                    Height = defaultHeight, Thickness = defaultThickness, Area = scope
                };
            }
        }

        private static double? PromptSliceNumber(Editor editor, string message, double value, bool positive)
        {
            var answer = editor.GetString(new PromptStringOptions(message)
            {
                UseDefaultValue = true,
                DefaultValue = value.ToString("G10", CultureInfo.InvariantCulture)
            });
            if (answer.Status == PromptStatus.None) return value;
            if (answer.Status != PromptStatus.OK) return null;
            if (TrySectionNumber(answer.StringResult, out double result) && (!positive || result > 0)) return result;
            editor.WriteMessage(positive ? Ui.Text("\nВведи положительное число.", "\nEnter a positive number.") : Ui.Text("\nВведи конечное число.", "\nEnter a finite number."));
            return null;
        }

        private static bool TrySectionNumber(string input, out double result) =>
            double.TryParse(input.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out result)
            && double.IsFinite(result);

        private static bool DisplayInteriorSlice(Document doc, ObjectId sourceId, SliceRange area, double low, double high, string key, bool keepView)
        {
            var editor = doc.Editor;
            var db = doc.Database;
            ObjectId previewId = ObjectId.Null;
            bool applied = false;
            Matrix3d previousUcs = editor.CurrentUserCoordinateSystem;
            object follow = Acad.GetSystemVariable("UCSFOLLOW");
            try
            {
                Acad.SetSystemVariable("UCSFOLLOW", 0);
                previewId = CreateInteriorCopy(db, sourceId, area.Area.HasValue);
                if (previewId.IsNull)
                {
                    editor.WriteMessage(Ui.Text("\nСними инверсию подрезки исходного облака и повтори сечение.", "\nTurn off inverted cropping on the source cloud, then run the section again."));
                    return false;
                }
                double pad = Math.Max(area.XMax - area.XMin, area.YMax - area.YMin) * 0.1;
                CropInteriorCopy(editor, previewId, area, pad, low, high);
                SaveInteriorSlice(db, sourceId, previewId, area, key);
                applied = true;
                if (!keepView)
                {
                    editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
                    editor.Command("_.PLAN", "_World");
                    ZoomWindow(editor, area.XMin - pad, area.YMin - pad, area.XMax + pad, area.YMax + pad);
                }
                SetFocusIndicator(true);
                editor.WriteMessage(Ui.Text($"\nВид сверху. Полоса от {low:G10} до {high:G10}. Для обводки вызови FPROOM.", $"\nTop view. Band from {low:G10} to {high:G10}. Run FPROOM to trace the room."));
            }
            catch (CadException ex) when (ex.ErrorStatus == ErrorStatus.UserBreak) { }
            catch (CadException ex) { editor.WriteMessage(Ui.Text("\nНе удалось построить срез. ", "\nCould not create the slice. ") + ex.ErrorStatus); }
            catch (InvalidOperationException ex) { editor.WriteMessage("\n" + ex.Message); }
            finally
            {
                if (!applied)
                {
                    editor.CurrentUserCoordinateSystem = previousUcs;
                    if (Exists(previewId))
                        using (var tr = db.TransactionManager.StartTransaction())
                        {
                            tr.GetObject(previewId, OpenMode.ForWrite, false, true).Erase();
                            tr.Commit();
                        }
                }
                Acad.SetSystemVariable("UCSFOLLOW", follow);
            }
            return applied;
        }

        private static ObjectId CreateInteriorCopy(Database db, ObjectId sourceId, bool preserveCrop)
        {
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var source = (PointCloudEx)tr.GetObject(sourceId, OpenMode.ForRead);
                if (preserveCrop && source.ShowCropped && source.CroppingInverted) return ObjectId.Null;
                var copy = CloneCloud(db, tr, sourceId);
                var id = copy.ObjectId;
                copy.LayerId = GetLayer(db, tr, InteriorSliceLayer, 7);
                var layer = (LayerTableRecord)tr.GetObject(copy.LayerId, OpenMode.ForWrite);
                layer.IsOff = false;
                layer.IsFrozen = false;
                copy.Visible = true;
                if (!preserveCrop || !source.ShowCropped)
                {
                    copy.clearCropping();
                    copy.CroppingInverted = false;
                }
                copy.ShowCropped = true;
                tr.Commit();
                return id;
            }
        }

        private static void CropInteriorCopy(Editor editor, ObjectId id, SliceRange area, double pad, double low, double high)
        {
            if (area.Area.HasValue)
            {
                PlanSectionArea(editor, Matrix3d.Identity, area.Area.Value);
                CropSectionRect(editor, id, area.Area.Value);
            }
            editor.CurrentUserCoordinateSystem = Projection(Point3d.Origin,
                Vector3d.XAxis, Vector3d.ZAxis, Vector3d.YAxis.Negate());
            editor.Command("_.PLAN", "_Current");
            ZoomWindow(editor, area.XMin - pad, area.ZMin - pad, area.XMax + pad, area.ZMax + pad);
            CropSectionRect(editor, id, new Extents3d(new Point3d(area.XMin - pad, low, 0),
                new Point3d(area.XMax + pad, high, 0)));
        }

        private static void SaveInteriorSlice(Database db, ObjectId sourceId, ObjectId previewId, SliceRange area, string key)
        {
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
                var source = (PointCloudEx)tr.GetObject(sourceId, OpenMode.ForWrite, false, true);
                short visible = source.Visible ? (short)1 : (short)0;
                var state = new List<TypedValue>
                {
                    new TypedValue((int)DxfCode.SoftPointerId, sourceId),
                    new TypedValue((int)DxfCode.SoftPointerId, previewId),
                    new TypedValue((int)DxfCode.Int16, visible),
                    new TypedValue((int)DxfCode.Real, area.XMin),
                    new TypedValue((int)DxfCode.Real, area.YMin),
                    new TypedValue((int)DxfCode.Real, area.XMax),
                    new TypedValue((int)DxfCode.Real, area.YMax)
                };
                AddSectionGuides(db, tr, SectionAreaGuides(area.Area), state);
                RegisterWorkingView(tr, dict, key, state.ToArray());
                SetCutRecord(tr, dict, InteriorSliceKey,
                    new TypedValue((int)DxfCode.SoftPointerId, sourceId),
                    new TypedValue((int)DxfCode.Real, area.Height),
                    new TypedValue((int)DxfCode.Real, area.Thickness));
                tr.Commit();
            }
        }
    }
}
