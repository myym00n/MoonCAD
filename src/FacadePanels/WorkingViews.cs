using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string WorkingViewsKey = "FACADE_PANELS_WORKING_VIEWS";
        private const string LastWorkingViewKey = "FACADE_PANELS_LAST_WORKING_VIEW";

        private sealed record WorkingView(string Key, TypedValue[] State)
        {
            public ObjectId Target => (ObjectId)State[0].Value;
            public ObjectId Preview => (ObjectId)State[1].Value;
            public bool IsFragment => Key.StartsWith("F", StringComparison.Ordinal);
            public bool TargetWasVisible => (short)State[2].Value != 0;
            public IEnumerable<ObjectId> Guides => State.Skip(7).Select(value => (ObjectId)value.Value);
            public override string ToString()
            {
                string number = Key.Substring(1).TrimStart('0');
                return Ui.Text($"Фрагмент {number}", $"Fragment {number}");
            }
        }

        private static DBDictionary WorkingDictionary(Transaction tr, DBDictionary root, bool create = false)
        {
            if (root.Contains(WorkingViewsKey))
                return (DBDictionary)tr.GetObject(root.GetAt(WorkingViewsKey), create ? OpenMode.ForWrite : OpenMode.ForRead);
            if (!create) return null;
            if (!root.IsWriteEnabled) root.UpgradeOpen();
            var dict = new DBDictionary();
            root.SetAt(WorkingViewsKey, dict);
            tr.AddNewlyCreatedDBObject(dict, true);
            return dict;
        }

        private static List<WorkingView> ReadWorkingViews(Transaction tr, DBDictionary root)
        {
            var result = new List<WorkingView>();
            var dict = WorkingDictionary(tr, root);
            if (dict == null) return result;
            foreach (DBDictionaryEntry row in dict)
            {
                using var buffer = ((Xrecord)tr.GetObject(row.Value, OpenMode.ForRead)).Data;
                var view = new WorkingView(row.Key, buffer.AsArray());
                if (Exists(view.Preview)) result.Add(view);
            }
            return result;
        }

        private static string NewFragmentKey(DBDictionary dict)
        {
            for (int i = 1; ; i++)
                if (!dict.Contains($"F{i:0000}")) return $"F{i:0000}";
        }

        private static void MigrateWorkingViews(Transaction tr, DBDictionary root)
        {
            if (!root.Contains(FocusKey)) return;
            var old = (Xrecord)tr.GetObject(root.GetAt(FocusKey), OpenMode.ForWrite);
            using var buffer = old.Data;
            var state = buffer.AsArray();
            var preview = (ObjectId)state[1].Value;
            var dict = WorkingDictionary(tr, root, true);
            string key = NewFragmentKey(dict);
            if (root.Contains(ActiveCutKey))
            {
                using var active = ((Xrecord)tr.GetObject(root.GetAt(ActiveCutKey), OpenMode.ForRead)).Data;
                var values = active.AsArray();
                if (Equals(values[1].Value, preview)) key = (string)values[0].Value;
            }
            if (Exists(preview))
            {
                SetCutRecord(tr, dict, key, state);
                SetLastWorkingView(tr, root, key);
            }
            old.Erase();
        }

        private static string LastWorkingView(Transaction tr, DBDictionary root)
        {
            if (!root.Contains(LastWorkingViewKey)) return "";
            using var data = ((Xrecord)tr.GetObject(root.GetAt(LastWorkingViewKey), OpenMode.ForRead)).Data;
            return (string)data.AsArray()[0].Value ?? "";
        }

        private static void SetLastWorkingView(Transaction tr, DBDictionary root, string key)
        {
            if (!root.IsWriteEnabled) root.UpgradeOpen();
            SetCutRecord(tr, root, LastWorkingViewKey, new TypedValue((int)DxfCode.Text, key));
        }

        private static void RegisterWorkingView(Transaction tr, DBDictionary root, string key, TypedValue[] state)
        {
            MigrateWorkingViews(tr, root);
            var dict = WorkingDictionary(tr, root, true);
            key ??= NewFragmentKey(dict);
            var view = new WorkingView(key, state);
            var existing = ReadWorkingViews(tr, root);
            var replacement = existing.Find(item => item.Key == key);
            var shared = existing.Find(item => item.Target == view.Target && IsUnfoldVisible(tr, item.Preview));
            if (shared != null)
                state[2] = new TypedValue((int)DxfCode.Int16, (short)(shared.TargetWasVisible ? 1 : 0));
            if (replacement != null)
            {
                SetWorkingVisibility(tr, root, replacement, false, false);
                EraseWorkingObjects(tr, replacement);
            }
            SetCutRecord(tr, dict, key, state);
            SetWorkingVisibility(tr, root, view, true, true);
        }

        private static void SetWorkingVisibility(Transaction tr, DBDictionary root, WorkingView view,
            bool visible, bool select)
        {
            SetUnfoldVisible(tr, view.Preview, visible);
            foreach (var guide in view.Guides) SetUnfoldVisible(tr, guide, visible);
            if (view.Target != view.Preview && Exists(view.Target))
            {
                bool hasOther = ReadWorkingViews(tr, root).Any(item => item.Key != view.Key &&
                    item.Target == view.Target && IsUnfoldVisible(tr, item.Preview));
                SetUnfoldVisible(tr, view.Target, !visible && !hasOther && view.TargetWasVisible);
            }
            if (visible && select) SetLastWorkingView(tr, root, view.Key);
        }

        private static void EraseWorkingObjects(Transaction tr, WorkingView view)
        {
            foreach (var id in new[] { view.Preview }.Concat(view.Guides))
                if (Exists(id)) tr.GetObject(id, OpenMode.ForWrite, false, true).Erase();
        }

        private static bool SetSavedWorkVisibility(Database db, string key, bool visible)
        {
            using var tr = db.TransactionManager.StartTransaction();
            var root = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            MigrateWorkingViews(tr, root);
            var view = ReadWorkingViews(tr, root).Find(item => item.Key == key);
            if (view == null) return false;
            SetWorkingVisibility(tr, root, view, visible, true);
            tr.Commit();
            return true;
        }

        private static bool IsWorkingViewShown(Database db, string key)
        {
            using var tr = db.TransactionManager.StartOpenCloseTransaction();
            var root = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            return ReadWorkingViews(tr, root).Exists(view => view.Key == key && IsUnfoldVisible(tr, view.Preview));
        }

        [CommandMethod("FPFRAGMENTVIS")]
        public void SetFragmentVisibility()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (!InModel(doc.Editor)) return;
            var key = doc.Editor.GetString(Ui.Text("\nНомер фрагмента: ", "\nFragment number: "));
            if (key.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK) return;
            var show = doc.Editor.GetInteger(Ui.Text("\n1 — показать, 0 — скрыть: ", "\n1 to show, 0 to hide: "));
            if (show.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK) return;
            if (key.StringResult.StartsWith("F", StringComparison.OrdinalIgnoreCase) &&
                SetSavedWorkVisibility(doc.Database, key.StringResult.ToUpperInvariant(), show.Value != 0))
                doc.Editor.Regen();
        }
    }
}
