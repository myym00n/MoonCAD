using System;
using System.Collections.Generic;
using System.Linq;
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
        private const string RelatedViewsKey = "FP_RELATED_VIEWS";
        private const string FocusKey = "FACADE_PANELS_ACTIVE_FOCUS";

        private static void RememberRelatedViews(Transaction tr, PointCloudEx front,
            IReadOnlyList<(PointCloudEx Cloud, Matrix3d WorldFromFront)> related, Extents3d frontBounds)
        {
            if (front.ExtensionDictionary.IsNull) front.CreateExtensionDictionary();
            var dict = (DBDictionary)tr.GetObject(front.ExtensionDictionary, OpenMode.ForWrite);
            var data = new List<TypedValue>();
            foreach (double value in new[] { frontBounds.MinPoint.X, frontBounds.MinPoint.Y, frontBounds.MinPoint.Z,
                frontBounds.MaxPoint.X, frontBounds.MaxPoint.Y, frontBounds.MaxPoint.Z })
                data.Add(new TypedValue((int)DxfCode.Real, value));
            foreach (var (cloud, transform) in related)
            {
                data.Add(new TypedValue((int)DxfCode.SoftPointerId, cloud.ObjectId));
                foreach (double value in transform.ToArray())
                    data.Add(new TypedValue((int)DxfCode.Real, value));
            }
            foreach (double value in new[] { front.Location.X, front.Location.Y, front.Location.Z })
                data.Add(new TypedValue((int)DxfCode.Real, value));
            SetCutRecord(tr, dict, RelatedViewsKey, data.ToArray());
        }

        private static void AddRecord(Transaction tr, DBDictionary dict, string key, params TypedValue[] values)
        {
            using (var data = new ResultBuffer(values))
            using (var record = new Xrecord { Data = data, XlateReferences = true })
            {
                dict.SetAt(key, record);
                tr.AddNewlyCreatedDBObject(record, true);
            }
        }

        private static bool Exists(ObjectId id) => !id.IsNull && id.IsValid && !id.IsErased;

        private static void ForgetRelatedViews(Transaction tr, PointCloudEx copy)
        {
            if (copy.ExtensionDictionary.IsNull) return;
            var dict = (DBDictionary)tr.GetObject(copy.ExtensionDictionary, OpenMode.ForRead);
            if (dict.Contains(RelatedViewsKey))
                tr.GetObject(dict.GetAt(RelatedViewsKey), OpenMode.ForWrite).Erase();
        }

        [CommandMethod("FPFOCUS", CommandFlags.UsePickSet)]
        public void FocusFacadeElement()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            var db = doc.Database;
            ObjectId frontId = PickFrontView(doc);
            if (frontId.IsNull) return;
            string requestedUnfoldView = null;
            UnfoldLayout unfold;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                unfold = ReadUnfold(db, tr);
            var unfoldFace = unfold?.Faces.Find(face => face.CloudParts.Contains(frontId));
            if (unfoldFace != null)
            {
                var options = new PromptKeywordOptions(Ui.Text("\nВ каком вспомогательном виде показать этот элемент: ", "\nWhich auxiliary view should show this element: "));
                AddRussianKeyword(options.Keywords, "Top", "Сверху");
                AddRussianKeyword(options.Keywords, "Left", "Левый");
                AddRussianKeyword(options.Keywords, "Right", "Правый");
                options.Keywords.Default = "Top";
                var choice = editor.GetKeywords(options);
                if (choice.Status != PromptStatus.OK && choice.Status != PromptStatus.None) return;
                requestedUnfoldView = KeywordName(choice, "Top");
                try
                {
                    using var tr = db.TransactionManager.StartTransaction();
                    if (!EnsureUnfoldAuxView(doc, tr, unfold, unfoldFace, requestedUnfoldView.ToUpperInvariant()).HasValue) return;
                    tr.Commit();
                }
                catch (CadException ex)
                {
                    editor.WriteMessage(Ui.Text("\nВспомогательный вид не создан. AutoCAD: ", "\nAuxiliary view not created. AutoCAD: ") + ex.ErrorStatus);
                    return;
                }
                catch (InvalidOperationException ex) { editor.WriteMessage("\n" + ex.Message); return; }
            }
            var views = new Dictionary<string, (ObjectId Id, Matrix3d FromFront)>();
            Extents3d frontBounds;
            bool legacy;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var front = (PointCloudEx)tr.GetObject(frontId, OpenMode.ForRead);
                var dict = front.ExtensionDictionary.IsNull ? null :
                    (DBDictionary)tr.GetObject(front.ExtensionDictionary, OpenMode.ForRead);
                legacy = dict == null || !dict.Contains(RelatedViewsKey);
                frontBounds = front.GeometricExtents;
                if (!legacy)
                using (var data = ((Xrecord)tr.GetObject(dict.GetAt(RelatedViewsKey), OpenMode.ForRead)).Data)
                {
                    var values = data.AsArray();
                    var min = new Point3d((double)values[0].Value, (double)values[1].Value, (double)values[2].Value);
                    var max = new Point3d((double)values[3].Value, (double)values[4].Value, (double)values[5].Value);
                    frontBounds = new Extents3d(min, max);
                    for (int i = 6; i + 16 < values.Length - 3; i += 17)
                    {
                        if (!(values[i].Value is ObjectId id) || !Exists(id)) continue;
                        var cloud = (PointCloudEx)tr.GetObject(id, OpenMode.ForRead);
                        var layer = (LayerTableRecord)tr.GetObject(cloud.LayerId, OpenMode.ForRead);
                        if (layer.IsOff || layer.IsFrozen || layer.IsLocked) continue;
                        var original = new Matrix3d(values.Skip(i + 1).Take(16).Select(value => (double)value.Value).ToArray());
                        var transform = Matrix3d.Displacement(cloud.Location - front.Location.TransformBy(original)) * original;
                        if (cloud.Layer == TopLayer) views["Top"] = (id, transform);
                        if (cloud.Layer == LeftLayer) views["Left"] = (id, transform);
                        if (cloud.Layer == SideLayer) views["Right"] = (id, transform);
                    }
                    frontBounds.TransformBy(Matrix3d.Displacement(front.Location - FrontLocation(values)));
                }
            }
            ObjectId targetId;
            Matrix3d transformToTarget;
            if (requestedUnfoldView != null)
            {
                if (!views.TryGetValue(requestedUnfoldView, out var selected))
                {
                    editor.WriteMessage(Ui.Text("\nВключи и разблокируй слой выбранного вспомогательного вида.", "\nTurn on and unlock the layer of the selected auxiliary view."));
                    return;
                }
                (targetId, transformToTarget) = selected;
            }
            else if (legacy)
            {
                var target = PickLegacyAuxiliary(doc, frontId);
                if (!target.HasValue) return;
                (targetId, transformToTarget) = target.Value;
            }
            else
            {
                if (views.Count == 0)
                {
                    editor.WriteMessage(Ui.Text("\nВключи или разблокируй хотя бы один вспомогательный вид этого фасада.", "\nTurn on or unlock at least one auxiliary view of this façade."));
                    return;
                }
                var options = new PromptKeywordOptions(Ui.Text("\nВ каком вспомогательном виде показать только этот элемент: ", "\nWhich auxiliary view should show only this element: "));
                if (views.ContainsKey("Top")) AddRussianKeyword(options.Keywords, "Top", "Сверху");
                if (views.ContainsKey("Left")) AddRussianKeyword(options.Keywords, "Left", "Левый");
                if (views.ContainsKey("Right")) AddRussianKeyword(options.Keywords, "Right", "Правый");
                string defaultView = views.Keys.First();
                options.Keywords.Default = defaultView;
                var keyword = editor.GetKeywords(options);
                if (keyword.Status != PromptStatus.OK && keyword.Status != PromptStatus.None) return;
                (targetId, transformToTarget) = views[KeywordName(keyword, defaultView)];
            }
            var first = editor.GetPoint(Ui.Text("\nПервый угол рамки вокруг фрагмента на фронтальном виде: ", "\nFirst corner of the fragment outline in the front view: "));
            if (first.Status != PromptStatus.OK) return;
            var second = editor.GetCorner(Ui.Text("\nПротивоположный угол рамки: ", "\nOpposite corner of the outline: "), first.Value);
            if (second.Status != PromptStatus.OK) return;
            var minX = Math.Max(frontBounds.MinPoint.X, Math.Min(first.Value.X, second.Value.X));
            var maxX = Math.Min(frontBounds.MaxPoint.X, Math.Max(first.Value.X, second.Value.X));
            var minY = Math.Max(frontBounds.MinPoint.Y, Math.Min(first.Value.Y, second.Value.Y));
            var maxY = Math.Min(frontBounds.MaxPoint.Y, Math.Max(first.Value.Y, second.Value.Y));
            if (maxX - minX < 1e-8 || maxY - minY < 1e-8)
            {
                editor.WriteMessage(Ui.Text("\nРамка должна пересекать выбранный фронтальный вид и иметь ширину и высоту.", "\nThe outline must intersect the selected front view and have nonzero width and height."));
                return;
            }

            var fullAuxiliary = frontBounds;
            fullAuxiliary.TransformBy(transformToTarget);
            var crop = new Extents3d(new Point3d(minX, minY, frontBounds.MinPoint.Z),
                new Point3d(maxX, maxY, frontBounds.MaxPoint.Z));
            bool above;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                above = ((PointCloudEx)tr.GetObject(targetId, OpenMode.ForRead)).Layer == TopLayer;
            var projectedCrop = crop;
            projectedCrop.TransformBy(transformToTarget);
            FrameAuxiliaryPlacement(editor, frontBounds, projectedCrop);
            double? shift = PickAuxiliaryOffset(editor, AxisCenter(projectedCrop, above), above);
            if (!shift.HasValue) return;
            var split = new PromptKeywordOptions(Ui.Text("\nОткрыть второе видовое окно для фрагмента? ", "\nOpen a second viewport for the fragment? ")) { AllowNone = true };
            AddRussianKeyword(split.Keywords, "Yes", "Да");
            AddRussianKeyword(split.Keywords, "No", "Нет");
            split.Keywords.Default = "Yes";
            var answer = editor.GetKeywords(split);
            if (answer.Status != PromptStatus.OK && answer.Status != PromptStatus.None) return;
            ShowWorkingProjection(doc, frontId, targetId, frontBounds, crop, transformToTarget, above, shift.Value,
                fullAuxiliary, false, Array.Empty<(Point3d, Point3d)>(), string.Empty, keepView: KeywordName(answer, "Yes") == "No");
        }

        private static ObjectId PickFrontView(Document doc)
        {
            var editor = doc.Editor;
            var implied = editor.SelectImplied();
            ObjectId frontId;
            if (implied.Status == PromptStatus.OK && implied.Value.Count == 1 &&
                implied.Value[0].ObjectId.ObjectClass.DxfName == CloudDxfName)
            {
                frontId = implied.Value[0].ObjectId;
                editor.SetImpliedSelection(Array.Empty<ObjectId>());
            }
            else
            {
                var selection = new PromptEntityOptions(Ui.Text("\nВыбери фронтальный вид нужного фасада в раскладке: ", "\nSelect the front view of the façade in the layout: "));
                selection.SetRejectMessage(Ui.Text("\nВыбери облако точек.", "\nSelect a point cloud."));
                selection.AddAllowedClass(typeof(PointCloudEx), true);
                var selected = editor.GetEntity(selection);
                if (selected.Status != PromptStatus.OK) return ObjectId.Null;
                frontId = selected.ObjectId;
            }
            using (var tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
                if (((PointCloudEx)tr.GetObject(frontId, OpenMode.ForRead)).Layer == FrontLayer) return frontId;
            editor.WriteMessage(Ui.Text("\nВыбери фронтальный вид комплекта FPLAYOUT или FPPROJECT.", "\nSelect the front view of an FPLAYOUT or FPPROJECT set."));
            return ObjectId.Null;
        }

        private static double AxisCenter(Extents3d bounds, bool plan) => plan
            ? (bounds.MinPoint.Y + bounds.MaxPoint.Y) / 2
            : (bounds.MinPoint.X + bounds.MaxPoint.X) / 2;

        private static double? PickAuxiliaryOffset(Editor editor, double center, bool plan)
        {
            var pick = editor.GetPoint(new PromptPointOptions(plan
                ? Ui.Text("\nКликни выше или ниже фасада. Общий X сохранится <предложенное место>: ", "\nClick above or below the façade to keep the same X coordinate <suggested location>: ")
                : Ui.Text("\nКликни слева или справа от фасада. Общая высота сохранится <предложенное место>: ", "\nClick to the left or right of the façade to keep the same elevation <suggested location>: "))
                { AllowNone = true });
            if (pick.Status == PromptStatus.None) return 0;
            if (pick.Status != PromptStatus.OK) return null;
            return (plan ? pick.Value.Y : pick.Value.X) - center;
        }

        private static void FrameAuxiliaryPlacement(Editor editor, Extents3d front, Extents3d auxiliary)
        {
            double left = Math.Min(front.MinPoint.X, auxiliary.MinPoint.X);
            double right = Math.Max(front.MaxPoint.X, auxiliary.MaxPoint.X);
            double bottom = Math.Min(front.MinPoint.Y, auxiliary.MinPoint.Y);
            double top = Math.Max(front.MaxPoint.Y, auxiliary.MaxPoint.Y);
            double pad = Math.Max(right - left, top - bottom) * 0.15;
            ZoomWindow(editor, left - pad, bottom - pad, right + pad, top + pad);
        }

        private static bool ShowWorkingProjection(Document doc, ObjectId frontId, ObjectId targetId,
            Extents3d frontBounds, Extents3d crop, Matrix3d transform, bool plan, double shift,
            Extents3d restoreBounds, bool wholeCloud, IReadOnlyList<(Point3d Start, Point3d End)> limits,
            string projectionLayer, bool keepView = false, Action<Editor, ObjectId> additionalCrop = null,
            Extents3d? displayBounds = null, string sectionKey = null)
        {
            var db = doc.Database;
            var editor = doc.Editor;
            double moveX = plan ? 0 : shift;
            double moveY = plan ? shift : 0;
            ObjectId previewId = ObjectId.Null;
            bool applied = false;
            try
            {
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var copy = CloneCloud(db, tr, frontId);
                    previewId = copy.ObjectId;
                    var front = (PointCloudEx)tr.GetObject(frontId, OpenMode.ForRead);
                    if (!wholeCloud && front.ShowCropped && front.CroppingInverted)
                    {
                        editor.WriteMessage(Ui.Text("\nСними инверсию подрезки главного вида и выдели фрагмент ещё раз.", "\nTurn off inverted cropping on the main view and select the fragment again."));
                        return false;
                    }
                    ForgetRelatedViews(tr, copy);
                    if (wholeCloud || !front.ShowCropped)
                    {
                        copy.clearCropping();
                        copy.CroppingInverted = false;
                    }
                    if (targetId.IsNull) copy.LayerId = db.LayerZero;
                    copy.Visible = true;
                    copy.ShowCropped = true;
                    tr.Commit();
                }
                CropSectionRect(editor, previewId, crop);
                additionalCrop?.Invoke(editor, previewId);
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var preview = (PointCloudEx)tr.GetObject(previewId, OpenMode.ForWrite);
                    if (!preview.TransformBy(transform))
                    {
                        editor.WriteMessage(Ui.Text("\nAutoCAD не смог повернуть выделенный фрагмент.", "\nAutoCAD could not rotate the selected fragment."));
                        return false;
                    }
                    if (Math.Abs(shift) > 1e-8)
                    {
                        var position = preview.Location;
                        preview.Location = new Point3d(position.X + moveX, position.Y + moveY, position.Z);
                    }
                    var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
                    bool wasVisible = true;
                    if (targetId.IsNull)
                    {
                        preview.LayerId = GetLayer(db, tr, projectionLayer, 7);
                        var layer = (LayerTableRecord)tr.GetObject(preview.LayerId, OpenMode.ForWrite);
                        layer.IsOff = false;
                        layer.IsFrozen = false;
                    }
                    else
                    {
                        var target = (PointCloudEx)tr.GetObject(targetId, OpenMode.ForWrite);
                        preview.LayerId = target.LayerId;
                        wasVisible = target.Visible;
                    }
                    var state = new List<TypedValue>
                    {
                        new TypedValue((int)DxfCode.SoftPointerId, targetId.IsNull ? previewId : targetId),
                        new TypedValue((int)DxfCode.SoftPointerId, previewId),
                        new TypedValue((int)DxfCode.Int16, wasVisible ? (short)1 : (short)0),
                        new TypedValue((int)DxfCode.Real, restoreBounds.MinPoint.X),
                        new TypedValue((int)DxfCode.Real, restoreBounds.MinPoint.Y),
                        new TypedValue((int)DxfCode.Real, restoreBounds.MaxPoint.X),
                        new TypedValue((int)DxfCode.Real, restoreBounds.MaxPoint.Y)
                    };
                    AddSectionGuides(db, tr, limits, state);
                    RegisterWorkingView(tr, dict, sectionKey, state.ToArray());
                    tr.Commit();
                    applied = true;
                }
                var focusBounds = displayBounds ?? crop;
                if (!displayBounds.HasValue) focusBounds.TransformBy(transform);
                var min = focusBounds.MinPoint;
                var max = focusBounds.MaxPoint;
                focusBounds = new Extents3d(new Point3d(min.X + moveX, min.Y + moveY, min.Z),
                    new Point3d(max.X + moveX, max.Y + moveY, max.Z));
                SetFocusIndicator(true);
                if (!keepView) ArrangeFocusViews(doc, frontBounds, focusBounds);
                editor.WriteMessage(Ui.Text("\nРабочая проекция готова. Для возврата нажми «Вернуть полный вид» (FPRESTORE).", "\nThe working view is ready. Use Restore full view (FPRESTORE) to close it."));
            }
            catch (CadException ex) when (ex.ErrorStatus == ErrorStatus.UserBreak) { }
            catch (CadException ex)
            {
                editor.WriteMessage(Ui.Text("\nAutoCAD прервал настройку фрагмента. ", "\nAutoCAD interrupted fragment setup. ") + ex.ErrorStatus);
            }
            catch (InvalidOperationException ex) { editor.WriteMessage("\n" + ex.Message); }
            finally
            {
                if (!applied && Exists(previewId))
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        tr.GetObject(previewId, OpenMode.ForWrite).Erase();
                        tr.Commit();
                    }
            }
            return applied;
        }

        private static void AddSectionGuides(Database db, Transaction tr,
            IReadOnlyList<(Point3d Start, Point3d End)> limits, List<TypedValue> state)
        {
            if (limits.Count == 0) return;
            var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
            var layer = GetLayer(db, tr, "FP-Границы сечения", 2);
            foreach (var (start, end) in limits)
            {
                using var line = new Line(start, end) { LayerId = layer };
                model.AppendEntity(line);
                tr.AddNewlyCreatedDBObject(line, true);
                state.Add(new TypedValue((int)DxfCode.SoftPointerId, line.ObjectId));
            }
        }

        private static Point3d FrontLocation(TypedValue[] values) =>
            new Point3d((double)values[values.Length - 3].Value, (double)values[values.Length - 2].Value,
                (double)values[values.Length - 1].Value);

        private static (ObjectId Id, Matrix3d FromFront)? PickLegacyAuxiliary(Document doc, ObjectId frontId)
        {
            var editor = doc.Editor;
            var prompt = new PromptEntityOptions(Ui.Text("\nВ старой раскладке выбери верхний или боковой вид этого же фасада: ", "\nSelect the top or side view of the same façade in the old layout: "));
            prompt.SetRejectMessage(Ui.Text("\nВыбери вспомогательное облако точек.", "\nSelect the auxiliary point cloud."));
            prompt.AddAllowedClass(typeof(PointCloudEx), true);
            var selected = editor.GetEntity(prompt);
            if (selected.Status != PromptStatus.OK) return null;
            using (var tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
            {
                var front = (PointCloudEx)tr.GetObject(frontId, OpenMode.ForRead);
                var target = (PointCloudEx)tr.GetObject(selected.ObjectId, OpenMode.ForRead);
                if (target.PointCloudDefExId == front.PointCloudDefExId)
                {
                    Matrix3d? rotation = target.Layer switch
                    {
                        TopLayer => Projection(Point3d.Origin, Vector3d.XAxis, Vector3d.ZAxis, Vector3d.YAxis.Negate()),
                        LeftLayer => Projection(Point3d.Origin, Vector3d.ZAxis.Negate(), Vector3d.YAxis, Vector3d.XAxis),
                        SideLayer => Projection(Point3d.Origin, Vector3d.ZAxis, Vector3d.YAxis, Vector3d.XAxis.Negate()),
                        _ => null
                    };
                    var layer = (LayerTableRecord)tr.GetObject(target.LayerId, OpenMode.ForRead);
                    if (rotation.HasValue && !layer.IsOff && !layer.IsFrozen && !layer.IsLocked)
                    {
                        var offset = target.Location - front.Location.TransformBy(rotation.Value);
                        return (selected.ObjectId, Matrix3d.Displacement(offset) * rotation.Value);
                    }
                }
            }
            editor.WriteMessage(Ui.Text("\nНужен доступный верхний или боковой вид этого же фасада.", "\nAn accessible top or side view of the same façade is required."));
            return null;
        }

        [CommandMethod("FPRESTORE")]
        public void RestoreFacadeElement()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (!RestoreFocus(doc.Database, out var fullAuxiliary))
            {
                SetFocusIndicator(false);
                doc.Editor.WriteMessage(Ui.Text("\nВ чертеже нет активного фрагмента или сечения.", "\nThere is no active fragment or section in this drawing."));
                return;
            }
            SetFocusIndicator(false);
            if (doc.Database.TileMode && fullAuxiliary.HasValue)
            {
                var panes = ActiveModelViewports(doc.Database);
                if (panes.Count >= 2)
                {
                    int current = Convert.ToInt32(Acad.GetSystemVariable("CVPORT"));
                    try { SetFocusView(doc.Editor, panes[1], fullAuxiliary.Value); }
                    finally
                    {
                        if (Convert.ToInt32(Acad.GetSystemVariable("CVPORT")) != current)
                            Acad.SetSystemVariable("CVPORT", current);
                    }
                }
            }
            doc.Editor.Regen();
            doc.Editor.WriteMessage(Ui.Text("\nРабочая проекция закрыта. Начерченные направляющие сохранены.", "\nWorking view closed. Drawn guide lines were kept."));
        }

        [CommandMethod("FPONEVIEW")]
        public void ReturnToSingleViewport()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var panes = ActiveModelViewports(doc.Database);
            if (panes.Count > 1)
            {
                if (Convert.ToInt32(Acad.GetSystemVariable("CVPORT")) != panes[0])
                    Acad.SetSystemVariable("CVPORT", panes[0]);
                editor.Command("_.-VPORTS", "_Single");
            }
            editor.Regen();
        }

        private static bool RestoreFocus(Database db, out Extents3d? fullAuxiliary)
        {
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
                bool restored = RestoreFocus(tr, dict, out fullAuxiliary);
                tr.Commit();
                return restored;
            }
        }

        private static bool RestoreFocus(Transaction tr, DBDictionary dict, out Extents3d? fullAuxiliary)
        {
            fullAuxiliary = null;
            MigrateWorkingViews(tr, dict);
            var active = LastWorkingView(tr, dict);
            var views = ReadWorkingViews(tr, dict).Where(item => IsUnfoldVisible(tr, item.Preview)).ToList();
            var view = views.Find(item => item.Key == active) ?? views.LastOrDefault();
            if (view == null) return false;
            SetWorkingVisibility(tr, dict, view, false, false);
            var values = view.State;
            fullAuxiliary = new Extents3d(new Point3d((double)values[3].Value, (double)values[4].Value, 0),
                new Point3d((double)values[5].Value, (double)values[6].Value, 0));
            return true;
        }

        private static void ArrangeFocusViews(Document doc, Extents3d front, Extents3d auxiliary)
        {
            var editor = doc.Editor;
            int current = Convert.ToInt32(Acad.GetSystemVariable("CVPORT"));
            try
            {
                var panes = ActiveModelViewports(doc.Database);
                if (panes.Count < 2)
                {
                    editor.Command("_.-VPORTS", "_2", "_Horizontal");
                    panes = ActiveModelViewports(doc.Database);
                }
                if (panes.Count < 2)
                {
                    editor.WriteMessage(Ui.Text("\nФрагмент создан. Второе видовое окно можно открыть вручную.", "\nFragment created. You can open a second viewport manually."));
                    return;
                }
                current = panes[0];
                SetFocusView(editor, panes[1], auxiliary);
                SetFocusView(editor, panes[0], front);
            }
            catch (CadException)
            {
                editor.WriteMessage(Ui.Text("\nФрагмент создан. Второе видовое окно можно открыть вручную.", "\nFragment created. You can open a second viewport manually."));
            }
            finally
            {
                if (Convert.ToInt32(Acad.GetSystemVariable("CVPORT")) != current)
                    Acad.SetSystemVariable("CVPORT", current);
                editor.Regen();
            }
        }

        private static List<int> ActiveModelViewports(Database db)
        {
            var panes = new List<(int Number, Point2d Corner)>();
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var table = (ViewportTable)tr.GetObject(db.ViewportTableId, OpenMode.ForRead);
                foreach (ObjectId id in table)
                {
                    var pane = (ViewportTableRecord)tr.GetObject(id, OpenMode.ForRead);
                    if (pane.Name.Equals("*Active", StringComparison.OrdinalIgnoreCase) && pane.Number > 1)
                        panes.Add((pane.Number, pane.LowerLeftCorner));
                }
            }
            return panes.OrderBy(pane => pane.Corner.X).ThenByDescending(pane => pane.Corner.Y)
                .Select(pane => pane.Number).ToList();
        }

        private static void SetFocusView(Editor editor, int number, Extents3d bounds)
        {
            if (Convert.ToInt32(Acad.GetSystemVariable("CVPORT")) != number)
                Acad.SetSystemVariable("CVPORT", number);
            editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
            editor.Command("_.PLAN", "_World");
            var min = bounds.MinPoint;
            var max = bounds.MaxPoint;
            double pad = Math.Max(max.X - min.X, max.Y - min.Y) * 0.12;
            if (pad > 1e-8) ZoomWindow(editor, min.X - pad, min.Y - pad, max.X + pad, max.Y + pad);
        }
    }
}
