using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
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
        private const string UnfoldKey = "FACADE_PANELS_UNFOLD";
        private const string UnfoldAuxKey = "FACADE_PANELS_UNFOLD_AUX";
        private const string UnfoldGuideLayer = "FP-Границы развёртки";
        private const string UnfoldDatumLayer = "FP-Отметка развёртки";
        private static readonly short[] UnfoldColors = { 4, 2, 6, 3, 30, 140, 210, 80 };
        private static CheckedListBox unfoldList;
        private static CheckedListBox unfoldZoneList;
        private static TextBox unfoldSpacingField;
        private static CheckBox unfoldSpacingCheck;
        private static bool refreshingUnfold;

        private sealed record UnfoldEdge(Point3d Start, Point3d End, double Bulge, double Length);
        private sealed record UnfoldFace(int Number, double Start, double Length, bool Curved,
            ObjectId Plan, ObjectId Base, ObjectId Label, ObjectId Cloud,
            ObjectId StartGuide = default, ObjectId EndGuide = default, UnfoldEdge Edge = null, List<UnfoldZone> Zones = null,
            ObjectId CornerGuide = default)
        {
            public IEnumerable<ObjectId> CloudParts => Zones != null ? Zones.Select(zone => zone.Cloud) : new[] { Cloud };
            public override string ToString() =>
                $"{Number:00}  ·  {(Curved ? Ui.Text("Дуга", "Arc") : Ui.Text("Фасад", "Façade"))}  ·  {Length:G7}";
        }

        private sealed record UnfoldLayout(double Left, double Right, double Low, double High,
            double Datum, double Depth, List<UnfoldFace> Faces, ObjectId DatumGuide = default,
            ObjectId Source = default, double WorldDatum = 0, double Spacing = 0, bool Spaced = false)
        {
            public double Gap => Math.Max((High - Low) * 0.12, Depth);
        }

        private static Control UnfoldPage()
        {
            var page = new PalettePage();
            page.Action(Ui.Text("По контуру", "From footprint"), "FPUNFOLD", "◇",
                Ui.Text("Нарисуй контур здания сверху или выбери готовую полилинию. Затем задай глубину.", "Draw a building footprint in plan or select an existing polyline. Then set the depth."));
            page.Action(Ui.Text("Скрыть / показать линии", "Show / hide guides"), "FPUNFOLDGUIDES", "⊟",
                Ui.Text("Переключи видимость направляющих, рамок зон и красной отметки. Облака останутся на месте.", "Toggle guides, zone outlines and the red datum line. The point clouds stay visible."));
            page.AddReadout(Ui.Text("Фасады в порядке обхода", "Façades in perimeter order"));
            page.Action(Ui.Text("Восстановить по рамкам", "Restore from outlines"), "FPUNFOLDREPAIR", "↻",
                Ui.Text("Восстановить недостающие проекции из исходного облака по сохранённым зонам.", "Recreate missing projections from the source cloud and saved depth outlines."));
            unfoldList = new CheckedListBox
            {
                Height = 145, CheckOnClick = false, IntegralHeight = false,
                BackColor = Color.FromArgb(39, 48, 54), ForeColor = Color.White
            };
            unfoldList.ItemCheck += (_, e) =>
            {
                if (refreshingUnfold || unfoldList.Items[e.Index] is not UnfoldFace face) return;
                PalettePage.Run($"FPUNFOLDSHOW {face.Number} {(e.NewValue == CheckState.Checked ? 1 : 0)}");
            };
            page.AddList(unfoldList, Ui.Text("Галочка показывает цветную границу и развёрнутый фасад. Выбери строку для временных видов.", "Check a façade to show its colored outline and unfolded cloud. Select a row to create auxiliary views."));
            page.Action(Ui.Text("Показать все", "Show all"), "FPUNFOLDSHOW 0 1", "⊞", Ui.Text("Покажи все участки развёртки.", "Show all façades in the unfolding."));
            page.Action(Ui.Text("Скрыть все", "Hide all"), "FPUNFOLDSHOW 0 0", "⊟", Ui.Text("Скрой все участки. Отметка и вертикали стыков останутся на чертеже.", "Hide all façades. The datum line and vertical joint guides stay visible."));
            void RunForFace(string action)
            {
                if (unfoldList.SelectedItem is UnfoldFace face)
                    PalettePage.Run($"FPUNFOLDVIEW {face.Number} {action}");
            }
            page.Action(Ui.Text("Перейти к фасаду", "Go to façade"), "FPUNFOLDVIEW", "▣", Ui.Text("Приблизь выбранный фасад.", "Zoom to the selected façade."),
                () => RunForFace("Front"));
            page.Action(Ui.Text("Сверху", "Top"), "FPUNFOLDVIEW", "↑", Ui.Text("Покажи вид сверху с общей координатой вдоль фасада.", "Show a top view aligned to the façade X axis."),
                () => RunForFace("Top"));
            page.Action(Ui.Text("Слева", "Left"), "FPUNFOLDVIEW", "←", Ui.Text("Покажи вид слева с общей отметкой высоты.", "Show the left view at the same elevation."),
                () => RunForFace("Left"));
            page.Action(Ui.Text("Справа", "Right"), "FPUNFOLDVIEW", "→", Ui.Text("Покажи вид справа с общей отметкой высоты.", "Show the right view at the same elevation."),
                () => RunForFace("Right"));
            page.Action(Ui.Text("Закончить с фасадом", "Finish façade"), "FPUNFOLDEND", "✓",
                Ui.Text("Убери временные виды. Фасады, отметка и начерченные линии сохранятся.", "Remove auxiliary views. Façades, datum lines and drawn geometry are kept."));
            page.Action(Ui.Text("Удалить выбранный фасад", "Delete selected façade"), "FPUNFOLDDELETE", "×",
                Ui.Text("Удалить фасад, его разметку и все его зоны из DWG и списка. Исходное облако сохранится.", "Delete the façade, its guides and all its zones from the DWG and list. Keep the source cloud."),
                () => RequestUnfoldDeletion(false));
            page.AddReadout(Ui.Text("Зоны глубины", "Depth zones"));
            unfoldZoneList = new CheckedListBox
            {
                Height = 108, CheckOnClick = false, IntegralHeight = false,
                BackColor = Color.FromArgb(39, 48, 54), ForeColor = Color.White
            };
            unfoldZoneList.ItemCheck += (_, e) =>
            {
                if (refreshingUnfold || unfoldZoneList.Items[e.Index] is not UnfoldZone zone) return;
                PalettePage.Run($"FPUNFOLDZONE {zone.Face} {zone.Number} {(e.NewValue == CheckState.Checked ? 1 : 0)}");
            };
            page.AddList(unfoldZoneList, Ui.Text("Галочка показывает границу зоны в плане и её точки на включённом фасаде.", "Check a zone to show its outline in plan and its points on the visible façade."));
            page.Action(Ui.Text("Удалить выбранную зону", "Delete selected zone"), "FPUNFOLDDELETE", "×",
                Ui.Text("Удалить рамку и её облако. Вместе с последней зоной удаляется фасад.", "Delete the outline and its cloud. Deleting the last zone also removes the façade."),
                () => RequestUnfoldDeletion(true));
            page.Action(Ui.Text("Добавить зону к фасаду", "Add zone to façade"), "FPUNFOLDADDZONE", "+",
                Ui.Text("Выбери фасад выше, затем задай одну или несколько зон в плане.", "Select a façade above, then draw one or more zones in plan."), () =>
                {
                    if (unfoldList.SelectedItem is UnfoldFace face)
                        PalettePage.Run($"FPUNFOLDADDZONE {face.Number}");
                });
            page.Action(Ui.Text("Пересчитать зоны", "Rebuild zones"), "FPUNFOLDREFRESHZONES", "↻",
                Ui.Text("Перестрой облака по сохранённым рамкам. Учитывается вся ширина и глубина каждой зоны.", "Rebuild the clouds from the saved outlines, using each zone's full width and depth."));
            page.AddReadout(Ui.Text("Промежутки между фасадами", "Spacing between façades"));
            var spacing = page.SectionInput(Ui.Text("Зазор", "Gap"), Ui.Text("Расстояние между соседними фасадами в единицах DWG.", "Spacing between adjacent façades in drawing units."),
                (Ui.Text("Задать", "Set"), value => SetUnfoldSpacingFromPalette("Set", value)));
            unfoldSpacingField = spacing.Field;
            unfoldSpacingCheck = page.AddCheck(Ui.Text("Раздвинуть фасады", "Apply spacing"), false, value =>
            {
                if (refreshingUnfold) return;
                if (value && TrySectionNumber(unfoldSpacingField.Text, out double gap) && gap > 0)
                    SetUnfoldSpacingFromPalette("Set", unfoldSpacingField.Text);
                else SetUnfoldSpacingFromPalette(value ? "On" : "Off", null);
            });
            return page;
        }

        private static void SetUnfoldSpacingFromPalette(string mode, string input)
        {
            if (mode != "Set") PalettePage.Run($"FPUNFOLDGAP {mode}");
            else if (TrySectionNumber(input, out double value) && value >= 0)
                PalettePage.Run($"FPUNFOLDGAP Set {value.ToString("R", CultureInfo.InvariantCulture)}");
            else Acad.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(Ui.Text("\nВведи неотрицательный зазор в единицах DWG.", "\nEnter a nonnegative gap in drawing units."));
        }

        private static void RefreshUnfoldList(Database db)
        {
            var selected = (unfoldList.SelectedItem as UnfoldFace)?.Base;
            var selectedZone = (unfoldZoneList.SelectedItem as UnfoldZone)?.Border;
            refreshingUnfold = true;
            unfoldList.BeginUpdate();
            unfoldZoneList.BeginUpdate();
            try
            {
                unfoldList.Items.Clear();
                unfoldZoneList.Items.Clear();
                using var tr = db.TransactionManager.StartOpenCloseTransaction();
                var layout = ReadUnfold(db, tr);
                RefreshUnfoldMap(tr, layout);
                unfoldSpacingField.Text = (layout?.Spacing ?? 0).ToString("G15", CultureInfo.CurrentCulture);
                unfoldSpacingCheck.Checked = layout?.Spaced == true;
                unfoldSpacingField.Enabled = unfoldSpacingCheck.Enabled = layout != null;
                if (layout == null) return;
                foreach (var face in layout.Faces)
                {
                    bool visible = Exists(face.Base) && ((Entity)tr.GetObject(face.Base, OpenMode.ForRead)).Visible;
                    int index = unfoldList.Items.Add(face, visible);
                    if (face.Base == selected) unfoldList.SelectedIndex = index;
                    if (face.Zones != null)
                        foreach (var zone in face.Zones)
                        {
                            int row = unfoldZoneList.Items.Add(zone, Exists(zone.Border) &&
                                ((Entity)tr.GetObject(zone.Border, OpenMode.ForRead)).Visible);
                            if (zone.Border == selectedZone) unfoldZoneList.SelectedIndex = row;
                        }
                }
            }
            finally
            {
                unfoldList.EndUpdate();
                unfoldZoneList.EndUpdate();
                refreshingUnfold = false;
            }
        }

        [CommandMethod("FPUNFOLD", CommandFlags.UsePickSet)]
        public void CreateBuildingUnfold()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var db = doc.Database;
            UnfoldLayout existing;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction()) existing = ReadUnfold(db, tr);
            if (existing != null)
            {
                editor.WriteMessage(Ui.Text("\nВ этом DWG уже есть развёртка. Открываю её список.", "\nThis DWG already contains an unfolding. Opening its list."));
                ShowUnfoldPalette();
                return;
            }

            var activeSlice = VisibleLevelCut(db);
            var sourceId = activeSlice?.Cloud ?? FindLayoutSource(doc);
            if (sourceId.IsNull) return;
            using var previousView = editor.GetCurrentView();
            var previousUcs = editor.CurrentUserCoordinateSystem;
            var ucsFollow = Acad.GetSystemVariable("UCSFOLLOW");
            var created = new List<ObjectId>();
            bool complete = false;
            try
            {
                Acad.SetSystemVariable("UCSFOLLOW", 0);
                editor.SetImpliedSelection(Array.Empty<ObjectId>());
                PrepareUnfoldTop(editor);
                var bounds = SectionCloudBounds(db, sourceId);
                var contour = PickUnfoldContour(doc, activeSlice?.Center ?? bounds.MinPoint.Z);
                if (!contour.HasValue) return;
                var (edges, draft) = contour.Value;
                using var drawnContour = draft;
                var setup = PickUnfoldSetup(doc, bounds, edges, previousView, previousUcs);
                if (setup == null) return;
                var pickedZones = setup.Zones;
                double length = edges.Sum(edge => edge.Length);
                double depth = pickedZones.SelectMany(list => list).Select(zone => zone.Depth).DefaultIfEmpty().Max();

                double firstX = setup.Placement.X, lineY = setup.Placement.Y;
                double low = Math.Min(lineY, lineY + bounds.MinPoint.Z - setup.Height);
                double high = Math.Max(lineY, lineY + bounds.MaxPoint.Z - setup.Height);
                double padding = Math.Max((high - low) * 0.06, length * 0.012);
                double spacing = 1.5 * (db.Insunits == UnitsValue.Undefined ? 1 :
                    UnitsConverter.GetConversionFactor(UnitsValue.Meters, db.Insunits));
                var starts = new double[edges.Count];
                double past = firstX;
                for (int i = 0; i < edges.Count; i++)
                {
                    var left = pickedZones[i].Select(zone => zone.Bounds.MinPoint.X).DefaultIfEmpty().Min();
                    var right = pickedZones[i].Select(zone => zone.Bounds.MaxPoint.X).DefaultIfEmpty().Max();
                    starts[i] = i == 0 ? firstX : past + spacing - Math.Min(0, left);
                    past = starts[i] + Math.Max(edges[i].Length, right);
                }
                var layout = new UnfoldLayout(firstX, starts[starts.Length - 1] + edges[edges.Count - 1].Length, low - padding, high + padding,
                    lineY, depth, new List<UnfoldFace>(), Source: sourceId, WorldDatum: setup.Height, Spacing: spacing, Spaced: true);
                var cloudParts = edges.Select(_ => new List<ObjectId>()).ToArray();
                for (int i = 0; i < edges.Count; i++)
                {
                    for (int j = 0; j < pickedZones[i].Count; j++)
                    {
                        editor.WriteMessage(Ui.Text($"\nФасад {i + 1}/{edges.Count}, зона {j + 1}/{pickedZones[i].Count}.", $"\nFaçade {i + 1}/{edges.Count}, zone {j + 1}/{pickedZones[i].Count}."));
                        var part = CreateUnfoldFront(doc, sourceId, edges[i], pickedZones[i][j], starts[i], lineY, setup.Height);
                        created.Add(part);
                        cloudParts[i].Add(part);
                    }
                }

                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
                    var guides = GetLayer(db, tr, UnfoldGuideLayer, 4);
                    if (drawnContour != null)
                    {
                        drawnContour.LayerId = GetLayer(db, tr, "FP-Контур развёртки", 8);
                        model.AppendEntity(drawnContour);
                        tr.AddNewlyCreatedDBObject(drawnContour, true);
                    }
                    var red = GetLayer(db, tr, UnfoldDatumLayer, 1);
                    var redId = DrawUnfoldEntity(model, tr, new Line(new Point3d(firstX - padding, lineY, 0),
                        new Point3d(layout.Right + padding, lineY, 0)) { LayerId = red });
                    layout = layout with { DatumGuide = redId };
                    if (setup.DatumSegment.HasValue) WriteDatumSegment(db, tr, setup.DatumSegment.Value);
                    for (int i = 0; i < edges.Count; i++)
                    {
                        double x = starts[i];
                        var edge = edges[i];
                        short color = UnfoldColors[i % UnfoldColors.Length];
                        var plan = MakeUnfoldContourGuide(edge);
                        plan.LayerId = guides;
                        plan.ColorIndex = color;
                        var planId = DrawUnfoldEntity(model, tr, plan);
                        var corner = ObjectId.Null;
                        if (bounds.MaxPoint.Z - bounds.MinPoint.Z > 1e-8)
                            corner = DrawUnfoldEntity(model, tr, new Line(
                                new Point3d(edge.Start.X, edge.Start.Y, bounds.MinPoint.Z),
                                new Point3d(edge.Start.X, edge.Start.Y, bounds.MaxPoint.Z))
                                { LayerId = guides, ColorIndex = color });
                        double end = x + edge.Length;
                        var baseId = DrawUnfoldEntity(model, tr, new Line(
                            new Point3d(x, layout.Low, 0), new Point3d(end, layout.Low, 0))
                            { LayerId = guides, ColorIndex = color });
                        var labelId = DrawUnfoldEntity(model, tr, new DBText
                        {
                            LayerId = guides, ColorIndex = color, Position = new Point3d(x + edge.Length * 0.1, layout.Low, 0),
                            Height = Math.Min(padding * 0.65, edge.Length * 0.25), TextString = (i + 1).ToString()
                        });
                        var start = DrawUnfoldBoundary(model, tr, guides, x, layout);
                        var finish = DrawUnfoldBoundary(model, tr, guides, end, layout);
                        var zones = new List<UnfoldZone>();
                        for (int j = 0; j < pickedZones[i].Count; j++)
                        {
                            zones.Add(DrawUnfoldZone(db, tr, model, i + 1, j + 1, edge,
                                pickedZones[i][j], cloudParts[i][j]));
                            RememberUnfoldFrontOrigin(tr, cloudParts[i][j], baseId, j + 1);
                        }
                        layout.Faces.Add(new UnfoldFace(i + 1, x, edge.Length, edge.Bulge != 0,
                            planId, baseId, labelId, ObjectId.Null, start, finish, edge, zones, corner));
                    }
                    ClearUnfoldAux(tr, (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite));
                    WriteUnfold(db, tr, layout);
                    tr.Commit();
                }
                complete = true;
                ZoomUnfoldStrip(db, editor, layout);
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    foreach (var id in created) SetUnfoldVisible(tr, id, true);
                    tr.Commit();
                }
                ShowUnfoldPalette();
            }
            catch (InvalidOperationException ex) { editor.WriteMessage("\n" + ex.Message); }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) when (ex.ErrorStatus == ErrorStatus.UserBreak) { }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) { editor.WriteMessage(Ui.Text("\nРазвёртка прервана. AutoCAD: ", "\nUnfolding stopped. AutoCAD: ") + ex.ErrorStatus); }
            finally
            {
                if (!complete)
                {
                    using var tr = db.TransactionManager.StartTransaction();
                    foreach (var id in created)
                        if (Exists(id)) tr.GetObject(id, OpenMode.ForWrite).Erase();
                    tr.Commit();
                    editor.CurrentUserCoordinateSystem = previousUcs;
                    editor.SetCurrentView(previousView);
                }
                Acad.SetSystemVariable("UCSFOLLOW", ucsFollow);
            }
        }

        private static List<UnfoldEdge> UnfoldEdges(Transaction tr, Entity contour, Point3d pick, double elevation)
        {
            var edges = new List<UnfoldEdge>();
            if (contour is Circle circle && Math.Abs(circle.Normal.Z) >= 1 - 1e-8)
            {
                var center = new Point3d(circle.Center.X, circle.Center.Y, elevation);
                var toPick = new Vector3d(pick.X - center.X, pick.Y - center.Y, 0);
                if (toPick.Length < 1e-8) toPick = Vector3d.XAxis;
                edges.Add(new UnfoldEdge(center + toPick.GetNormal() * circle.Radius,
                    center, double.PositiveInfinity, 2 * Math.PI * circle.Radius));
                return edges;
            }

            var vertices = new List<(Point3d Point, double Bulge)>();
            if (contour is Polyline path)
            {
                for (int i = 0; i < path.NumberOfVertices; i++)
                {
                    double bulge = !path.Closed && i == path.NumberOfVertices - 1 ? 0 : path.GetBulgeAt(i);
                    if (Math.Abs(bulge) > 1e-8 && Math.Abs(path.Normal.Z) < 1 - 1e-8)
                        throw new InvalidOperationException(Ui.Text("Дугу задай в горизонтальной плоскости.", "The arc must be in a horizontal plane."));
                    vertices.Add((path.GetPoint3dAt(i), bulge * Math.Sign(path.Normal.Z)));
                }
            }
            else if (contour is Polyline3d spatial && spatial.PolyType == Poly3dType.SimplePoly)
            {
                foreach (ObjectId id in spatial)
                    vertices.Add((((PolylineVertex3d)tr.GetObject(id, OpenMode.ForRead)).Position, 0));
            }
            else throw new InvalidOperationException(Ui.Text("Выбери обычную полилинию, 3D-полилинию из отрезков или окружность в плане.", "Select a standard polyline, a 3D polyline with straight segments, or a circle in plan."));

            if (vertices.Count < 2)
                throw new InvalidOperationException(Ui.Text("В контуре недостаточно вершин.", "The footprint has too few vertices."));

            var origin = vertices[0].Point;
            double area = 0;
            for (int i = 0; i < vertices.Count; i++)
            {
                var (start, bulge) = vertices[i];
                var end = vertices[(i + 1) % vertices.Count].Point;
                start = new Point3d(start.X, start.Y, elevation);
                end = new Point3d(end.X, end.Y, elevation);
                double dx = end.X - start.X;
                double dy = end.Y - start.Y;
                double chord = Math.Sqrt(dx * dx + dy * dy);
                if (chord < 1e-8) continue;
                double length = chord;
                var u = start - origin;
                var v = end - origin;
                area += (u.X * v.Y - u.Y * v.X) / 2;
                if (Math.Abs(bulge) > 1e-8)
                {
                    double angle = 4 * Math.Atan(bulge);
                    double radius = chord / (2 * Math.Sin(Math.Abs(angle) / 2));
                    length = radius * Math.Abs(angle);
                    area += radius * radius * (angle - Math.Sin(angle)) / 2;
                }
                else bulge = 0;
                edges.Add(new UnfoldEdge(start, end, bulge, length));
            }
            if (Math.Abs(area) < 1e-12) throw new InvalidOperationException(Ui.Text("Проверь, что контур охватывает здание.", "Check that the footprint encloses the building."));
            if (area < 0)
            {
                edges.Reverse();
                for (int i = 0; i < edges.Count; i++)
                {
                    var edge = edges[i];
                    edges[i] = new UnfoldEdge(edge.End, edge.Start, -edge.Bulge, edge.Length);
                }
            }
            return edges;
        }

        private static Entity MakeUnfoldContourGuide(UnfoldEdge edge)
        {
            if (edge.Bulge == 0) return new Line(edge.Start, edge.End);
            var plan = new Polyline { Elevation = edge.Start.Z };
            plan.AddVertexAt(0, new Point2d(edge.Start.X, edge.Start.Y),
                double.IsInfinity(edge.Bulge) ? 1 : edge.Bulge, 0, 0);
            if (double.IsInfinity(edge.Bulge))
            {
                var opposite = edge.End + (edge.End - edge.Start);
                plan.AddVertexAt(1, new Point2d(opposite.X, opposite.Y), 1, 0, 0);
                plan.Closed = true;
            }
            else plan.AddVertexAt(1, new Point2d(edge.End.X, edge.End.Y), 0, 0, 0);
            return plan;
        }

        private static ObjectId CreateUnfoldFront(Document doc, ObjectId source, UnfoldEdge edge,
            ZoneDraft zone, double startX, double lineY, double height)
        {
            var db = doc.Database;
            var editor = doc.Editor;
            var plan = UnfoldPlan(edge, height);
            ObjectId workingId = ObjectId.Null;
            bool complete = false;
            try
            {
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var cloud = CloneCloud(db, tr, source);
                    workingId = cloud.ObjectId;
                    cloud.LayerId = db.LayerZero;
                    cloud.Visible = true;
                    if (cloud.ShowCropped && cloud.CroppingInverted)
                        throw new InvalidOperationException(Ui.Text("Сними инверсию подрезки исходного облака.", "Turn off inverted cropping on the source cloud."));
                    if (!cloud.ShowCropped)
                    {
                        cloud.clearCropping();
                        cloud.CroppingInverted = false;
                    }
                    cloud.ShowCropped = true;
                    tr.Commit();
                }
                SetUnfoldCropView(editor, plan, zone.Bounds);
                CropUnfoldZone(editor, workingId, zone);
                using var result = db.TransactionManager.StartTransaction();
                var face = (PointCloudEx)result.GetObject(workingId, OpenMode.ForWrite);
                if (!face.TransformBy(UnfoldFrontTransform(edge, startX, lineY, height)))
                    throw new InvalidOperationException(Ui.Text("AutoCAD не смог повернуть зону фасада.", "AutoCAD could not rotate the façade zone."));
                face.Visible = false;
                face.LayerId = GetLayer(db, result, FrontLayer, 7);
                var layer = (LayerTableRecord)result.GetObject(face.LayerId, OpenMode.ForWrite);
                layer.IsOff = false;
                layer.IsFrozen = false;
                result.Commit();
                complete = true;
                return workingId;
            }
            finally
            {
                if (!complete && Exists(workingId))
                {
                    using var tr = db.TransactionManager.StartTransaction();
                    tr.GetObject(workingId, OpenMode.ForWrite).Erase();
                    tr.Commit();
                }
            }
        }

        private static ObjectId DrawUnfoldEntity(BlockTableRecord model, Transaction tr, Entity entity)
        {
            using (entity)
            {
                var id = model.AppendEntity(entity);
                tr.AddNewlyCreatedDBObject(entity, true);
                return id;
            }
        }

        private static ObjectId DrawUnfoldBoundary(BlockTableRecord model, Transaction tr, ObjectId layer, double x,
            UnfoldLayout layout, bool visible = true) => DrawUnfoldEntity(model, tr,
                new Line(new Point3d(x, layout.Low, 0), new Point3d(x, layout.High, 0)) { LayerId = layer, Visible = visible });

        private static void WriteUnfold(Database db, Transaction tr, UnfoldLayout layout)
        {
            var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            var data = new List<TypedValue>();
            void Real(double value) => data.Add(new TypedValue((int)DxfCode.Real, value));
            void Id(ObjectId value) => data.Add(!Exists(value) ? new TypedValue((int)DxfCode.Int16, (short)0)
                : new TypedValue((int)DxfCode.SoftPointerId, value));
            void Number(int value) => data.Add(new TypedValue((int)DxfCode.Int32, value));
            void Point(Point3d point) { Real(point.X); Real(point.Y); Real(point.Z); }
            data.Add(new TypedValue((int)DxfCode.Int16, (short)3));
            foreach (double value in new[] { layout.Left, layout.Right, layout.Low, layout.High, layout.Datum, layout.Depth })
                Real(value);
            Id(layout.DatumGuide);
            Id(layout.Source);
            Real(layout.WorldDatum);
            Real(layout.Spacing);
            Number(layout.Spaced ? 1 : 0);
            foreach (var face in layout.Faces)
            {
                Number(face.Number);
                Id(face.CornerGuide);
                Real(face.Start);
                Real(face.Length);
                data.Add(new TypedValue((int)DxfCode.Int16, (short)(face.Curved ? 1 : 0)));
                Id(face.Plan);
                Id(face.Base);
                Id(face.Label);
                Id(face.Cloud);
                Id(face.StartGuide);
                Id(face.EndGuide);
                Number(face.Edge == null ? 0 : 1);
                if (face.Edge != null)
                {
                    Point(face.Edge.Start);
                    Point(face.Edge.End);
                    Real(double.IsInfinity(face.Edge.Bulge) ? 0 : face.Edge.Bulge);
                }
                Number(face.Zones?.Count ?? 0);
                if (face.Zones != null)
                    foreach (var zone in face.Zones)
                    {
                        Number(zone.Number);
                        Id(zone.Border);
                        Id(zone.Cloud);
                        Real(zone.Depth);
                        Number(zone.BaseCropCount);
                    }
            }
            SetCutRecord(tr, dict, UnfoldKey, data.ToArray());
        }

        private static UnfoldLayout ReadUnfold(Database db, Transaction tr)
        {
            var layout = ReadStoredUnfold(db, tr);
            if (layout == null) return null;
            // A DWG may have been edited while the plug-in was not loaded.
            layout.Faces.RemoveAll(face =>
            {
                if (!Exists(face.Plan) || !Exists(face.Base) || (!face.Cloud.IsNull && !Exists(face.Cloud))) return true;
                if (face.Zones == null || face.Zones.Count == 0) return false;
                face.Zones.RemoveAll(zone => !Exists(zone.Border) || !Exists(zone.Cloud));
                return face.Zones.Count == 0;
            });
            return layout.Faces.Count == 0 ? null : layout;
        }

        private static UnfoldLayout ReadStoredUnfold(Database db, Transaction tr)
        {
            var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (!dict.Contains(UnfoldKey)) return null;
            var record = (Xrecord)tr.GetObject(dict.GetAt(UnfoldKey), OpenMode.ForRead);
            using var buffer = record.Data;
            var values = buffer.AsArray();
            if (values[0].TypeCode == (int)DxfCode.Int16) return ReadUnfoldVersioned(values);
            var faces = new List<UnfoldFace>();
            for (int i = 6; i + 6 < values.Length; i += 7)
            {
                bool curved = (short)values[i + 2].Value != 0;
                faces.Add(new UnfoldFace(faces.Count + 1, (double)values[i].Value, (double)values[i + 1].Value,
                    curved, (ObjectId)values[i + 3].Value, (ObjectId)values[i + 4].Value, (ObjectId)values[i + 5].Value,
                    curved ? ObjectId.Null : (ObjectId)values[i + 6].Value));
            }
            return new UnfoldLayout((double)values[0].Value, (double)values[1].Value, (double)values[2].Value,
                (double)values[3].Value, (double)values[4].Value, (double)values[5].Value, faces);
        }

        private static UnfoldLayout ReadUnfoldVersioned(TypedValue[] values)
        {
            bool storedCropCount = (short)values[0].Value >= 2;
            bool numbered = (short)values[0].Value >= 3;
            int i = 1;
            double Real() => (double)values[i++].Value;
            int Number() => (int)values[i++].Value;
            ObjectId Id() => values[i++].Value is ObjectId id ? id : ObjectId.Null;
            Point3d Point() => new Point3d(Real(), Real(), Real());
            double left = Real(), right = Real(), low = Real(), high = Real(), datum = Real(), depth = Real();
            var datumGuide = Id();
            var source = Id();
            double worldDatum = Real(), spacing = Real();
            bool spaced = Number() != 0;
            var faces = new List<UnfoldFace>();
            while (i < values.Length)
            {
                int faceNumber = numbered ? Number() : faces.Count + 1;
                var corner = numbered ? Id() : ObjectId.Null;
                double start = Real(), length = Real();
                bool curved = (short)values[i++].Value != 0;
                var plan = Id();
                var baseline = Id();
                var label = Id();
                var cloud = Id();
                var leftGuide = Id();
                var rightGuide = Id();
                UnfoldEdge edge = Number() == 0 ? null : new UnfoldEdge(Point(), Point(), Real(), length);
                int count = Number();
                var zones = new List<UnfoldZone>();
                while (zones.Count < count)
                    zones.Add(new UnfoldZone(faceNumber, numbered ? Number() : zones.Count + 1, Id(), Id(), Real(),
                        storedCropCount ? Number() : 0));
                faces.Add(new UnfoldFace(faceNumber, start, length, curved, plan, baseline, label, cloud,
                    leftGuide, rightGuide, edge, cloud.IsNull ? zones : null, corner));
            }
            return new UnfoldLayout(left, right, low, high, datum, depth, faces, datumGuide,
                source, worldDatum, spacing, spaced);
        }

        [CommandMethod("FPUNFOLDSHOW")]
        public void SetUnfoldVisibility()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var number = editor.GetInteger(Ui.Text("\nНомер фасада, 0 — все: ", "\nFaçade number, or 0 for all: "));
            if (number.Status != PromptStatus.OK) return;
            var show = editor.GetInteger(Ui.Text("\n1 — показать, 0 — скрыть: ", "\n1 to show, 0 to hide: "));
            if (show.Status != PromptStatus.OK) return;
            ChangeUnfoldVisibility(doc, (tr, layout) =>
            {
                foreach (var face in layout.Faces)
                    if (number.Value == 0 || face.Number == number.Value)
                    {
                        foreach (var id in new[] { face.Plan, face.Base, face.Label, face.Cloud })
                            SetUnfoldVisible(tr, id, show.Value != 0);
                        if (face.Zones != null)
                            foreach (var zone in face.Zones)
                                SetUnfoldVisible(tr, zone.Cloud, show.Value != 0 && IsUnfoldVisible(tr, zone.Border));
                    }
            });
        }

        [CommandMethod("FPUNFOLDVIEW")]
        public void ShowUnfoldView()
        {
            try { OpenUnfoldView(); }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                if (ex.ErrorStatus != ErrorStatus.UserBreak)
                    Acad.DocumentManager.MdiActiveDocument.Editor.WriteMessage(Ui.Text("\nВид не создан. Попробуй FPUNFOLDREPAIR. ", "\nView not created. Try FPUNFOLDREPAIR. ") + ex.ErrorStatus);
            }
            catch (InvalidOperationException ex) { Acad.DocumentManager.MdiActiveDocument.Editor.WriteMessage("\n" + ex.Message); }
        }

        private static void OpenUnfoldView()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            var number = editor.GetInteger(Ui.Text("\nНомер фасада: ", "\nFaçade number: "));
            if (number.Status != PromptStatus.OK) return;
            var mode = editor.GetString(Ui.Text("\nВид [Front/Top/Left/Right]: ", "\nView [Front/Top/Left/Right]: "));
            if (mode.Status != PromptStatus.OK) return;
            string view = mode.StringResult.ToUpperInvariant();
            var db = doc.Database;
            Extents3d result;
            double gap;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var layout = ReadUnfold(db, tr);
                var face = layout?.Faces.Find(item => item.Number == number.Value);
                if (face == null)
                {
                    editor.WriteMessage(Ui.Text("\nНет проекции фасада. Восстанови её командой FPUNFOLDREPAIR.", "\nMissing façade projection. Run FPUNFOLDREPAIR."));
                    return;
                }
                gap = layout.Gap;
                var framed = view == "FRONT" ? GetUnfoldFrontBounds(tr, layout, face) :
                    EnsureUnfoldAuxView(doc, tr, layout, face, view);
                if (!framed.HasValue) return;
                result = framed.Value;
                tr.Commit();
            }
            editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
            editor.Command("_.PLAN", "_World");
            ZoomUnfold(editor, result.MinPoint.X, result.MaxPoint.X, result.MinPoint.Y, result.MaxPoint.Y, gap);
        }

        private static Extents3d GetUnfoldFrontBounds(Transaction tr, UnfoldLayout layout, UnfoldFace face,
            bool includeHidden = false)
        {
            double left = face.Start, right = face.Start + face.Length;
            if (face.Edge != null && !face.Curved && face.Zones != null)
            {
                var toPlan = UnfoldPlan(face.Edge, face.Edge.Start.Z).Inverse();
                foreach (var zone in face.Zones)
                {
                    if (!Exists(zone.Border) || (!includeHidden && !IsUnfoldVisible(tr, zone.Border))) continue;
                    var border = (Polyline)tr.GetObject(zone.Border, OpenMode.ForRead);
                    for (int i = 0; i < border.NumberOfVertices; i++)
                    {
                        double x = face.Start + border.GetPoint3dAt(i).TransformBy(toPlan).X;
                        left = Math.Min(left, x);
                        right = Math.Max(right, x);
                    }
                }
            }
            return new Extents3d(new Point3d(left, layout.Low, -layout.Depth),
                new Point3d(right, layout.High, layout.Depth));
        }

        private static Extents3d? EnsureUnfoldAuxView(Document doc, Transaction tr, UnfoldLayout layout,
            UnfoldFace face, string direction)
        {
            var parts = face.CloudParts.Where(Exists).ToList();
            if (parts.Count == 0)
            {
                doc.Editor.WriteMessage(face.Curved ? Ui.Text("\nДля дуги ещё нет развёрнутого облака.", "\nThis curved façade has no unfolded point cloud yet.")
                    : Ui.Text("\nУ фасада пока нет зоны глубины.", "\nThis façade has no depth zone yet."));
                return null;
            }
            var bounds = GetUnfoldFrontBounds(tr, layout, face);
            double z = layout.Depth, gap = layout.Gap;
            string layer;
            Matrix3d transform;
            switch (direction)
            {
                case "TOP":
                    layer = TopLayer;
                    transform = Projection(new Point3d(0, layout.High + gap + z, layout.Datum),
                        Vector3d.XAxis, Vector3d.ZAxis, Vector3d.YAxis.Negate());
                    break;
                case "LEFT":
                    layer = LeftLayer;
                    transform = Projection(new Point3d(layout.Left - gap - z, 0, -face.Start),
                        Vector3d.ZAxis.Negate(), Vector3d.YAxis, Vector3d.XAxis);
                    break;
                case "RIGHT":
                    layer = SideLayer;
                    transform = Projection(new Point3d(layout.Right + gap + z, 0, face.Start + face.Length),
                        Vector3d.ZAxis, Vector3d.YAxis, Vector3d.XAxis.Negate());
                    break;
                default: return null;
            }
            var db = doc.Database;
            var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            var auxiliary = ReadUnfoldAux(tr, dict);
            if (auxiliary != null && (!Exists(auxiliary.Face) ||
                (auxiliary.Face != face.Base && auxiliary.Face != face.Cloud) ||
                auxiliary.Views.Any(v => !parts.Contains(v.Source) || !Exists(v.Copy))))
            {
                ClearUnfoldAux(tr, dict);
                auxiliary = null;
            }
            var related = auxiliary?.Views ?? new List<UnfoldAuxView>();
            foreach (var part in parts)
            {
                var front = (PointCloudEx)tr.GetObject(part, OpenMode.ForWrite);
                var views = related.Where(item => item.Source == part && Exists(item.Copy))
                    .Select(item => ((PointCloudEx)tr.GetObject(item.Copy, OpenMode.ForRead), item.Transform)).ToList();
                int existing = views.FindIndex(pair => pair.Item1.Layer == layer);
                if (existing >= 0 && !views[existing].Item2.IsEqualTo(transform))
                {
                    var old = views[existing].Item1;
                    related.RemoveAll(item => item.Copy == old.ObjectId);
                    old.UpgradeOpen();
                    old.Erase();
                    views.RemoveAt(existing);
                    existing = -1;
                }
                if (existing < 0)
                {
                    var copy = AddCloudView(db, tr, part, layer, transform);
                    ((LayerTableRecord)tr.GetObject(copy.LayerId, OpenMode.ForWrite)).IsFrozen = false;
                    copy.Visible = front.Visible;
                    ForgetRelatedViews(tr, copy);
                    related.Add(new UnfoldAuxView(part, copy.ObjectId, transform));
                    views.Add((copy, transform));
                }
                else
                {
                    var copy = views[existing].Item1;
                    var record = (LayerTableRecord)tr.GetObject(copy.LayerId, OpenMode.ForWrite);
                    record.IsOff = false;
                    record.IsFrozen = false;
                    SetUnfoldVisible(tr, copy.ObjectId, front.Visible);
                }
                RememberRelatedViews(tr, front, views, bounds);
            }
            WriteUnfoldAux(tr, dict, face.Base, related);
            SyncUnfoldAuxVisibility(db, tr);
            bounds.TransformBy(transform);
            return bounds;
        }

        [CommandMethod("FPUNFOLDEND")]
        public void FinishUnfoldFace()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;
            if (!InModel(editor)) return;
            UnfoldLayout layout;
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var dict = (DBDictionary)tr.GetObject(doc.Database.NamedObjectsDictionaryId, OpenMode.ForWrite);
                layout = ReadUnfold(doc.Database, tr);
                if (layout == null) return;
                if (dict.Contains(UnfoldAuxKey))
                {
                    ClearUnfoldAux(tr, dict);
                }
                tr.Commit();
            }
            ReturnToSingleViewport();
            editor.CurrentUserCoordinateSystem = Matrix3d.Identity;
            editor.Command("_.PLAN", "_World");
            ZoomUnfoldStrip(doc.Database, editor, layout);
        }

        private static void ClearUnfoldAux(Transaction tr, DBDictionary dict)
        {
            var auxiliary = ReadUnfoldAux(tr, dict);
            if (auxiliary == null) return;
            foreach (var source in auxiliary.Views.Select(item => item.Source).Distinct())
                if (Exists(source)) ForgetRelatedViews(tr, (PointCloudEx)tr.GetObject(source, OpenMode.ForWrite));
            foreach (var item in auxiliary.Views)
                if (Exists(item.Copy)) tr.GetObject(item.Copy, OpenMode.ForWrite).Erase();
            tr.GetObject(dict.GetAt(UnfoldAuxKey), OpenMode.ForWrite).Erase();
        }

        private sealed record UnfoldAuxView(ObjectId Source, ObjectId Copy, Matrix3d Transform);
        private sealed record UnfoldAuxiliary(ObjectId Face, List<UnfoldAuxView> Views);

        private static UnfoldAuxiliary ReadUnfoldAux(Transaction tr, DBDictionary dict)
        {
            if (!dict.Contains(UnfoldAuxKey)) return null;
            var record = (Xrecord)tr.GetObject(dict.GetAt(UnfoldAuxKey), OpenMode.ForRead);
            using var buffer = record.Data;
            var values = buffer.AsArray();
            bool versioned = values[0].TypeCode == (int)DxfCode.Int16;
            int i = versioned ? 1 : 0;
            var face = (ObjectId)values[i++].Value;
            var views = new List<UnfoldAuxView>();
            while (i < values.Length)
            {
                var source = versioned ? (ObjectId)values[i++].Value : face;
                var copy = (ObjectId)values[i++].Value;
                var matrix = new double[16];
                for (int j = 0; j < matrix.Length; j++) matrix[j] = (double)values[i++].Value;
                views.Add(new UnfoldAuxView(source, copy, new Matrix3d(matrix)));
            }
            return new UnfoldAuxiliary(face, views);
        }

        private static void WriteUnfoldAux(Transaction tr, DBDictionary dict, ObjectId face, List<UnfoldAuxView> views)
        {
            var data = new List<TypedValue> { new((int)DxfCode.Int16, (short)1), new((int)DxfCode.SoftPointerId, face) };
            foreach (var item in views)
            {
                if (!Exists(item.Source) || !Exists(item.Copy)) continue;
                data.Add(new TypedValue((int)DxfCode.SoftPointerId, item.Source));
                data.Add(new TypedValue((int)DxfCode.SoftPointerId, item.Copy));
                foreach (double value in item.Transform.ToArray()) data.Add(new TypedValue((int)DxfCode.Real, value));
            }
            SetCutRecord(tr, dict, UnfoldAuxKey, data.ToArray());
        }

        private static void SyncUnfoldAuxVisibility(Database db, Transaction tr)
        {
            var dict = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            var auxiliary = ReadUnfoldAux(tr, dict);
            if (auxiliary == null) return;
            var covered = new HashSet<ObjectId>(ReadWorkingViews(tr, dict)
                .Where(view => IsUnfoldVisible(tr, view.Preview)).Select(view => view.Target));
            foreach (var item in auxiliary.Views)
                SetUnfoldVisible(tr, item.Copy, IsUnfoldVisible(tr, item.Source) && !covered.Contains(item.Copy));
        }

        private static void ZoomUnfold(Editor editor, double left, double right, double low, double high, double gap) =>
            editor.Command("_.ZOOM", "_Window", "_non", new Point3d(left - gap, low - gap, 0),
                "_non", new Point3d(right + gap, high + gap, 0));

        private static void ZoomUnfoldStrip(Database db, Editor editor, UnfoldLayout layout)
        {
            double left = layout.Left, right = layout.Right;
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                foreach (var face in layout.Faces)
                {
                    if (!IsUnfoldVisible(tr, face.Base)) continue;
                    var bounds = GetUnfoldFrontBounds(tr, layout, face);
                    left = Math.Min(left, bounds.MinPoint.X);
                    right = Math.Max(right, bounds.MaxPoint.X);
                }
            double gap = layout.Gap;
            SetUnfoldCropView(editor, Matrix3d.Identity,
                new Extents3d(new Point3d(left - gap, layout.Low - gap, 0), new Point3d(right + gap, layout.High + gap, 0)));
        }
    }
}
