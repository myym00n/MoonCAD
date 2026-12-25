using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string DraftScaleKey = "MOONCAD_DRAFT_SCALE";
        private const string AnnotationLayer = "MC-SPDS-ANNOTATION";
        private const double DraftTextHeight = 3.5;

        private readonly record struct DraftScale(int Denominator, double MillimetersPerUnit)
        {
            public double PaperPerUnit => MillimetersPerUnit / Denominator;
            public double UnitsPerPaper => Denominator / MillimetersPerUnit;
        }

        [CommandMethod("FPDRAFTSCALE")]
        public void SetDraftScale()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (PromptDraftScale(doc.Editor, doc.Database, true) is not DraftScale scale) return;
            SaveDraftScale(doc.Database, scale);
            doc.Editor.WriteMessage(Ui.Text(
                $"\nМасштаб оформления 1:{scale.Denominator}. Один миллиметр бумаги соответствует {scale.UnitsPerPaper:G8} ед. модели.",
                $"\nDrafting scale 1:{scale.Denominator}. One millimeter on paper equals {scale.UnitsPerPaper:G8} model units."));
        }

        private static DraftScale? ReadDraftScale(Database db)
        {
            using var tr = db.TransactionManager.StartOpenCloseTransaction();
            var dictionary = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (!dictionary.Contains(DraftScaleKey)) return null;
            var xrecord = (Xrecord)tr.GetObject(dictionary.GetAt(DraftScaleKey), OpenMode.ForRead);
            using var data = xrecord.Data;
            if (data?.AsArray() is not TypedValue[] { Length: 2 } values ||
                values[0].Value is not int denominator || denominator <= 0 ||
                values[1].Value is not double units || !IsFiniteNumber(units) || units <= 0) return null;
            return new DraftScale(denominator, units);
        }

        private static void SaveDraftScale(Database db, DraftScale scale)
        {
            using var tr = db.TransactionManager.StartTransaction();
            var dictionary = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            Xrecord xrecord;
            if (dictionary.Contains(DraftScaleKey))
                xrecord = (Xrecord)tr.GetObject(dictionary.GetAt(DraftScaleKey), OpenMode.ForWrite);
            else
            {
                xrecord = new Xrecord();
                dictionary.SetAt(DraftScaleKey, xrecord);
                tr.AddNewlyCreatedDBObject(xrecord, true);
            }
            using var data = new ResultBuffer(new TypedValue((int)DxfCode.Int32, scale.Denominator),
                new TypedValue((int)DxfCode.Real, scale.MillimetersPerUnit));
            xrecord.Data = data;
            tr.Commit();
        }

        private static DraftScale? PromptDraftScale(Editor editor, Database db, bool confirmUnits)
        {
            var previous = ReadDraftScale(db);
            double mm = previous?.MillimetersPerUnit ?? (db.Insunits switch
            {
                UnitsValue.Millimeters => 1,
                UnitsValue.Centimeters => 10,
                UnitsValue.Meters => 1000,
                _ => 0
            });
            if (confirmUnits || mm == 0)
            {
                var options = new PromptKeywordOptions(Ui.Text(
                    "\nЧто соответствует одной единице модели: ", "\nWhat is one model unit: "));
                AddRussianKeyword(options.Keywords, "Millimeters", "Миллиметр");
                AddRussianKeyword(options.Keywords, "Centimeters", "Сантиметр");
                AddRussianKeyword(options.Keywords, "Meters", "Метр");
                options.AllowNone = mm > 0;
                if (mm > 0) options.Keywords.Default = mm == 1000 ? "Meters" : mm == 10 ? "Centimeters" : "Millimeters";
                var unit = editor.GetKeywords(options);
                if (unit.Status != PromptStatus.OK && unit.Status != PromptStatus.None) return null;
                if (unit.Status == PromptStatus.OK)
                    mm = KeywordName(unit) switch { "Meters" => 1000, "Centimeters" => 10, _ => 1 };
            }
            var denominator = editor.GetInteger(new PromptIntegerOptions(Ui.Text(
                "\nЗнаменатель масштаба печати (например 50 для 1:50): ", "\nPrint scale denominator (50 for 1:50): "))
            {
                AllowNone = true, UseDefaultValue = true, DefaultValue = previous?.Denominator ?? 50,
                LowerLimit = 1, UpperLimit = 1000000
            });
            if (denominator.Status == PromptStatus.None) return new DraftScale(previous?.Denominator ?? 50, mm);
            return denominator.Status == PromptStatus.OK ? new DraftScale(denominator.Value, mm) : null;
        }

        private static DraftScale? DraftScaleForDimensions(Editor editor, Database db)
        {
            if (ReadDraftScale(db) is DraftScale previous) return previous;
            if (PromptDraftScale(editor, db, true) is not DraftScale scale) return null;
            SaveDraftScale(db, scale);
            return scale;
        }

        [CommandMethod("FPSPDSDIM")]
        public void AddSpdsDimension()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InProjectionView(editor)) return;
            var mode = new PromptKeywordOptions(Ui.Text("\nРасположение размеров: ", "\nDimension direction: "))
                { AllowNone = true };
            AddRussianKeyword(mode.Keywords, "Horizontal", "Горизонтально");
            AddRussianKeyword(mode.Keywords, "Vertical", "Вертикально");
            AddRussianKeyword(mode.Keywords, "Aligned", "Вдоль");
            mode.Keywords.Default = "Horizontal";
            var direction = editor.GetKeywords(mode);
            if (direction.Status != PromptStatus.OK && direction.Status != PromptStatus.None) return;
            string kind = KeywordName(direction, "Horizontal");
            if (DraftScaleForDimensions(editor, doc.Database) is not DraftScale scale) return;

            var points = new List<Point3d>();
            using var markers = new PickMarkers();
            while (true)
            {
                var input = editor.GetPoint(new PromptPointOptions(points.Count == 0
                    ? Ui.Text("\nПервая точка размера: ", "\nFirst dimension point: ")
                    : Ui.Text("\nСледующая точка размерной цепочки. Enter — разместить размеры: ",
                        "\nNext dimension-chain point. Enter places the dimensions: "))
                    { AllowNone = points.Count >= 2 });
                if (input.Status == PromptStatus.None) break;
                if (input.Status != PromptStatus.OK) return;
                var point = DraftPoint(input.Value);
                if (points.Count > 0 && point.DistanceTo(points[points.Count - 1]) < 1e-8) continue;
                points.Add(point);
                markers.Add(editor, point, points.Count == 1);
                if (kind == "Aligned" && points.Count == 2) break;
            }

            if (kind != "Aligned") points.Sort((a, b) => kind == "Vertical" ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
            var anchor = editor.GetPoint(Ui.Text("\nПоложение размерной линии: ", "\nPosition of the dimension line: "));
            if (anchor.Status != PromptStatus.OK) return;
            markers.Dispose();
            var dimensionLine = DraftPoint(anchor.Value);
            var db = doc.Database;
            using var tr = db.TransactionManager.StartTransaction();
            var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
            var style = DraftDimensionStyle(db, tr, scale);
            var layer = GetLayer(db, tr, AnnotationLayer, 7);
            for (int i = 1; i < points.Count; i++)
            {
                var from = points[i - 1];
                var to = points[i];
                if (kind == "Horizontal" && Math.Abs(from.X - to.X) < 1e-8 ||
                    kind == "Vertical" && Math.Abs(from.Y - to.Y) < 1e-8) continue;
                using Dimension dimension = kind == "Aligned"
                    ? new AlignedDimension(from, to, dimensionLine, "", style)
                    : new RotatedDimension(kind == "Vertical" ? Math.PI / 2 : 0, from, to, dimensionLine, "", style);
                dimension.SetDatabaseDefaults(db);
                dimension.DimensionStyle = style;
                dimension.LayerId = layer;
                dimension.LineWeight = LineWeight.LineWeight018;
                AppendDraftEntity(model, tr, dimension);
            }
            tr.Commit();
        }

        private static ObjectId DraftDimensionStyle(Database db, Transaction tr, DraftScale scale)
        {
            string name = FormattableString.Invariant($"MC-SPDS-1_{scale.Denominator}-{scale.MillimetersPerUnit:G}mm");
            var table = (DimStyleTable)tr.GetObject(db.DimStyleTableId, OpenMode.ForRead);
            if (table.Has(name)) return table[name];
            var textStyle = DraftTextStyle(db, tr);
            using var style = new DimStyleTableRecord
            {
                Name = name, Dimtxsty = textStyle,
                Dimscale = scale.UnitsPerPaper, Dimlfac = scale.MillimetersPerUnit,
                // AutoCAD uses DIMTSZ as the half-projection on each axis of the oblique stroke.
                Dimlunit = 2, Dimdec = 0, Dimtxt = DraftTextHeight, Dimtsz = 3 / (2 * Math.Sqrt(2)),
                Dimdle = 2, Dimexe = 1.5, Dimexo = 0.8, Dimgap = 0.8, Dimtad = 1,
                Dimlwd = LineWeight.LineWeight018, Dimlwe = LineWeight.LineWeight018
            };
            table.UpgradeOpen();
            var result = table.Add(style);
            tr.AddNewlyCreatedDBObject(style, true);
            return result;
        }

        private static ObjectId DraftTextStyle(Database db, Transaction tr)
        {
            const string name = "MC-SPDS-TEXT";
            var table = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead);
            if (table.Has(name)) return table[name];
            using var style = new TextStyleTableRecord { Name = name, FileName = "isocp.shx" };
            table.UpgradeOpen();
            var result = table.Add(style);
            tr.AddNewlyCreatedDBObject(style, true);
            return result;
        }

        private static Point3d DraftPoint(Point3d point) => new(point.X, point.Y, 0);

        private static void AppendDraftEntity(BlockTableRecord space, Transaction tr, Entity entity)
        {
            space.AppendEntity(entity);
            tr.AddNewlyCreatedDBObject(entity, true);
        }
    }
}
