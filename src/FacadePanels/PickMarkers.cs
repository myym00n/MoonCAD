using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace FacadePanels
{
    internal sealed class PickMarkers : IDisposable
    {
        private const double Radius = 0.4;
        private readonly List<ObjectId> rings = new();
        private Editor editor;
        private Transaction preview;
        private BlockTableRecord space;
        private ObjectId layerId;

        public void Add(Editor editor, Point3d point, bool start = false)
        {
            if (preview == null) BeginPreview(editor);
            using var view = editor.GetCurrentView();
            var normal = view.ViewDirection.GetNormal();
            var center = point.TransformBy(editor.CurrentUserCoordinateSystem).TransformBy(Matrix3d.WorldToPlane(normal));
            using var ring = new Polyline(2);
            ring.SetDatabaseDefaults(editor.Document.Database);
            ring.LayerId = layerId;
            ring.Color = Autodesk.AutoCAD.Colors.Color.FromRgb(209, 66, 255);
            ring.Normal = normal;
            ring.Elevation = center.Z;
            // A geometric stroke stays visible with lineweight display turned off.
            double width = start ? 0.13 : 0.09;
            ring.AddVertexAt(0, new Point2d(center.X - Radius, center.Y), 1, width, width);
            ring.AddVertexAt(1, new Point2d(center.X + Radius, center.Y), 1, width, width);
            ring.Closed = true;
            space.AppendEntity(ring);
            preview.AddNewlyCreatedDBObject(ring, true);
            rings.Add(ring.ObjectId);
            Refresh();
        }

        private void BeginPreview(Editor editor)
        {
            this.editor = editor;
            var db = editor.Document.Database;
            // This transaction is always aborted before any permanent geometry is written.
            preview = db.TransactionManager.StartTransaction();
            space = (BlockTableRecord)preview.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
            var layers = (LayerTable)preview.GetObject(db.LayerTableId, OpenMode.ForWrite);
            using var layer = new LayerTableRecord { Name = $"MC-PICK-{Guid.NewGuid():N}", IsPlottable = false };
            layerId = layers.Add(layer);
            preview.AddNewlyCreatedDBObject(layer, true);
        }

        public void RemoveLast()
        {
            if (rings.Count == 0) return;
            preview.GetObject(rings[rings.Count - 1], OpenMode.ForWrite).Erase();
            rings.RemoveAt(rings.Count - 1);
            Refresh();
        }

        public void Dispose()
        {
            if (preview == null) return;
            var transaction = preview;
            preview = null;
            transaction.Dispose();
            rings.Clear();
            editor.UpdateScreen();
        }

        private void Refresh()
        {
            editor.Document.Database.TransactionManager.QueueForGraphicsFlush();
            editor.Document.TransactionManager.FlushGraphics();
            editor.UpdateScreen();
        }
    }
}
