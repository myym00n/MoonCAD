using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        internal static void WatchUnfoldDrawings(bool enable)
        {
            var docs = Acad.DocumentManager;
            if (enable) docs.DocumentActivated += OnUnfoldDocumentActivated;
            else docs.DocumentActivated -= OnUnfoldDocumentActivated;
            WatchUnfoldDocument(docs.MdiActiveDocument, enable);
        }

        private static void OnUnfoldDocumentActivated(object sender, DocumentCollectionEventArgs e)
            => WatchUnfoldDocument(e.Document, true);

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Document, UnfoldWatcher> UnfoldWatchers = new();

        private static void WatchUnfoldDocument(Document doc, bool enable)
        {
            if (doc == null) return;
            if (enable)
            {
                UnfoldWatchers.GetValue(doc, d => new UnfoldWatcher(d));
            }
            else if (UnfoldWatchers.TryGetValue(doc, out var watcher))
            {
                watcher.Detach(doc);
                UnfoldWatchers.Remove(doc);
            }
        }

        private sealed class UnfoldWatcher
        {
            private readonly HashSet<ObjectId> erased = new();
            private bool syncing;

            public UnfoldWatcher(Document doc)
            {
                doc.Database.ObjectErased += OnErased;
                doc.CommandEnded += OnCompleted;
                doc.CommandCancelled += OnAborted;
                doc.CommandFailed += OnAborted;
            }

            public void Detach(Document doc)
            {
                doc.Database.ObjectErased -= OnErased;
                doc.CommandEnded -= OnCompleted;
                doc.CommandCancelled -= OnAborted;
                doc.CommandFailed -= OnAborted;
            }

            // Do not open or modify other cloud entities inside a database notification.
            private void OnErased(object sender, ObjectErasedEventArgs e)
            {
                if (syncing || e.DBObject is not (Curve or PointCloudEx)) return;
                if (e.Erased) erased.Add(e.DBObject.ObjectId);
                else erased.Remove(e.DBObject.ObjectId);
            }

            private void OnAborted(object sender, CommandEventArgs e) => erased.Clear();

            private void OnCompleted(object sender, CommandEventArgs e)
            {
                if (syncing || erased.Count == 0 || sender is not Document doc) return;
                syncing = true;
                try
                {
                    if (e.GlobalCommandName is "UNDO" or "U" or "REDO" or "MREDO" or "OOPS" or "FPUNFOLDDELETE") return;
                    var db = doc.Database;
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        var layout = ReadStoredUnfold(db, tr);
                        if (layout == null || !RemoveUnfoldObjects(db, tr, layout, id => erased.Contains(id) && id.IsErased)) return;
                        tr.Commit();
                    }
                    if (unfoldList != null) RefreshPalette(doc);
                }
                catch (System.Exception ex)
                {
                    doc.Editor.WriteMessage(Ui.Text("\nНе удалось обновить развёртку. ", "\nCould not update unfolding. ") + ex.Message);
                }
                finally
                {
                    erased.Clear();
                    syncing = false;
                }
            }

            private static void RefreshPalette(Document doc)
            {
                if (doc == Acad.DocumentManager.MdiActiveDocument && palette?.Visible == true)
                    RefreshUnfoldList(doc.Database);
            }
        }

        private static void RequestUnfoldDeletion(bool zone)
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var id = zone ? (unfoldZoneList.SelectedItem as UnfoldZone)?.Border : (unfoldList.SelectedItem as UnfoldFace)?.Base;
            if (!id.HasValue || !Exists(id.Value) || id.Value.Database != doc.Database)
            {
                doc.Editor.WriteMessage(zone ? Ui.Text("\nВыбери зону глубины в списке.", "\nSelect a depth zone in the list.")
                    : Ui.Text("\nВыбери фасад в списке.", "\nSelect a façade in the list."));
                return;
            }
            PalettePage.Run($"FPUNFOLDDELETE {id.Value.Handle}");
        }

        [CommandMethod("FPUNFOLDDELETE")]
        public void DeleteUnfoldSelection()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var db = doc.Database;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var handle = editor.GetString(Ui.Text("\nИдентификатор из списка развёртки: ", "\nUnfolding list object handle: "));
            if (handle.Status != PromptStatus.OK) return;
            bool Matches(ObjectId id) => Exists(id) && string.Equals(id.Handle.ToString(), handle.StringResult, StringComparison.OrdinalIgnoreCase);
            try
            {
                using var tr = db.TransactionManager.StartTransaction();
                var layout = ReadUnfold(db, tr);
                var face = layout?.Faces.Find(f => Matches(f.Base) || f.Zones?.Any(z => Matches(z.Border)) == true);
                if (face == null) return;
                var zone = face.Zones?.Find(z => Matches(z.Border));
                string message = zone == null
                    ? Ui.Text($"\nУдалить фасад {face.Number} со всеми зонами и разметкой? ", $"\nDelete façade {face.Number} with all zones and guides? ")
                    : face.Zones.Count == 1
                        ? Ui.Text($"\nУдалить последнюю зону и фасад {face.Number}? ", $"\nDelete the last zone and façade {face.Number}? ")
                        : Ui.Text($"\nУдалить зону {zone.Number} фасада {face.Number} вместе с её облаком? ", $"\nDelete zone {zone.Number} of façade {face.Number} and its cloud? ");
                var prompt = new PromptKeywordOptions(message) { AllowNone = true };
                AddRussianKeyword(prompt.Keywords, "Yes", "Да");
                AddRussianKeyword(prompt.Keywords, "No", "Нет");
                prompt.Keywords.Default = "No";
                var answer = editor.GetKeywords(prompt);
                if (answer.Status != PromptStatus.OK || KeywordName(answer) != "Yes") return;
                var target = zone?.Border ?? face.Base;
                if (RemoveUnfoldObjects(db, tr, layout, id => id == target)) tr.Commit();
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                editor.WriteMessage(Ui.Text("\nУдаление отменено. AutoCAD: ", "\nDeletion cancelled. AutoCAD: ") + ex.ErrorStatus);
            }
        }

        private static bool RemoveUnfoldObjects(Database db, Transaction tr, UnfoldLayout layout, Func<ObjectId, bool> selected)
        {
            var remove = new HashSet<ObjectId>();
            foreach (var face in layout.Faces.ToArray())
            {
                bool whole = selected(face.Plan) || selected(face.Base) || (!face.Cloud.IsNull && selected(face.Cloud));
                if (face.Zones != null)
                {
                    var removed = face.Zones.RemoveAll(zone =>
                    {
                        if (!whole && !selected(zone.Cloud) && !selected(zone.Border)) return false;
                        remove.Add(zone.Cloud);
                        remove.Add(zone.Border);
                        return true;
                    });
                    if (removed > 0 && face.Zones.Count == 0) whole = true;
                }
                if (!whole) continue;
                remove.UnionWith(new[] { face.Plan, face.Base, face.Label, face.Cloud, face.StartGuide, face.EndGuide, face.CornerGuide });
                layout.Faces.Remove(face);
            }
            remove.Remove(ObjectId.Null);
            if (remove.Count == 0) return false;

            var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            var aux = ReadUnfoldAux(tr, dict);
            if (aux != null)
            {
                var removedViews = aux.Views.Where(v => remove.Contains(aux.Face) || remove.Contains(v.Source)).ToList();
                if (removedViews.Count > 0)
                {
                    remove.UnionWith(removedViews.Select(v => v.Copy));
                    var remaining = aux.Views.Except(removedViews).ToList();
                    if (remaining.Count == 0) tr.GetObject(dict.GetAt(UnfoldAuxKey), OpenMode.ForWrite).Erase();
                    else WriteUnfoldAux(tr, dict, aux.Face, remaining);
                }
            }
            if (layout.Faces.Count == 0)
            {
                remove.Add(layout.DatumGuide);
                tr.GetObject(dict.GetAt(UnfoldKey), OpenMode.ForWrite).Erase();
            }
            else WriteUnfold(db, tr, layout);

            remove.Remove(layout.Source);
            foreach (var id in remove)
                if (Exists(id)) tr.GetObject(id, OpenMode.ForWrite).Erase();
            return true;
        }
    }
}
