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
        [CommandMethod("FPUNFOLDREPAIR")]
        public void RepairUnfold()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            var db = doc.Database;
            var ed = doc.Editor;
            if (!InModel(ed)) return;
            var created = new Dictionary<ObjectId,ObjectId>();
            var ucs = ed.CurrentUserCoordinateSystem;
            using var view = ed.GetCurrentView();
            var follow = Acad.GetSystemVariable("UCSFOLLOW");
            bool committed = false;
            try
            {
                UnfoldLayout layout;
                List<PlannedUnfoldZone> drafts;
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    layout = ReadStoredUnfold(db,tr);
                    if (layout == null || !Exists(layout.Source) || tr.GetObject(layout.Source,OpenMode.ForRead) is not PointCloudEx)
                    {
                        ed.WriteMessage(Ui.Text("\nНет исходного облака или сохранённой развёртки.", "\nNo source cloud or saved unfolding."));
                        return;
                    }
                    drafts = ReadZoneDrafts(tr,layout,true).Where(z => Exists(z.Face.Plan)).ToList();
                    if (!drafts.Any(z => !Exists(z.Zone.Cloud) || !Exists(z.Face.Base)))
                    {
                        ed.WriteMessage(Ui.Text("\nНет пропавших проекций с сохранёнными рамками.", "\nNo missing projections with saved outlines."));
                        return;
                    }
                }
                Acad.SetSystemVariable("UCSFOLLOW",0);
                PrepareUnfoldTop(ed);
                foreach (var z in drafts.Where(z => !Exists(z.Zone.Cloud)))
                {
                    ed.WriteMessage(Ui.Text($"\nВосстановление фасада {z.Face.Number}, зона {z.Zone.Number}.", $"\nRestoring façade {z.Face.Number}, zone {z.Zone.Number}."));
                    created[z.Zone.Border] = CreateUnfoldFront(doc,layout.Source,z.Face.Edge,z.Draft,z.Face.Start,layout.Datum,layout.WorldDatum);
                }
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var model = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId,OpenMode.ForWrite);
                    var guides = GetLayer(db,tr,UnfoldGuideLayer,4);
                    ClearUnfoldAux(tr,(DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId,OpenMode.ForWrite));
                    if (!Exists(layout.DatumGuide))
                        layout = layout with { DatumGuide = DrawUnfoldEntity(model,tr,new Line(
                            new Point3d(layout.Left,layout.Datum,0),new Point3d(layout.Right,layout.Datum,0))
                            { LayerId = GetLayer(db,tr,UnfoldDatumLayer,1) }) };
                    foreach (var group in drafts.GroupBy(z => z.Face.Number))
                    {
                        var f = group.First().Face;
                        if (Exists(f.Base) && group.All(z => Exists(z.Zone.Cloud))) continue;
                        var color = UnfoldColors[(f.Number-1)%UnfoldColors.Length];
                        double x = f.Start, end = x+f.Length;
                        var baseline = Exists(f.Base) ? f.Base : DrawUnfoldEntity(model,tr,new Line(
                            new Point3d(x,layout.Low,0),new Point3d(end,layout.Low,0)){LayerId=guides,ColorIndex=color});
                        var label = Exists(f.Label) ? f.Label : DrawUnfoldEntity(model,tr,new DBText {
                            LayerId=guides,ColorIndex=color,Position=new Point3d(x+f.Length*0.1,layout.Low,0),
                            Height=Math.Min((layout.High-layout.Low)*0.035,f.Length*0.25),TextString=f.Number.ToString() });
                        foreach (var z in group)
                        {
                            var id = Exists(z.Zone.Cloud) ? z.Zone.Cloud : created[z.Zone.Border];
                            var cloud = (PointCloudEx)tr.GetObject(id,OpenMode.ForWrite);
                            RememberUnfoldFrontOrigin(tr,id,baseline,z.Zone.Number);
                            if (!Exists(z.Zone.Cloud))
                            {
                                cloud.Visible = IsUnfoldVisible(tr,baseline) && IsUnfoldVisible(tr,z.Zone.Border);
                                f.Zones[f.Zones.IndexOf(z.Zone)] = z.Zone with { Cloud=id,BaseCropCount=cloud.getCroppingCount() };
                            }
                        }
                        layout.Faces[layout.Faces.IndexOf(f)] = f with { Base=baseline,Label=label,
                            StartGuide=Exists(f.StartGuide)?f.StartGuide:DrawUnfoldBoundary(model,tr,guides,x,layout),
                            EndGuide=Exists(f.EndGuide)?f.EndGuide:DrawUnfoldBoundary(model,tr,guides,end,layout) };
                    }
                    WriteUnfold(db,tr,layout);
                    tr.Commit();
                    committed = true;
                }
                ZoomUnfoldStrip(db,ed,layout);
                ed.WriteMessage(Ui.Text($"\nВосстановлено облаков: {created.Count}.", $"\nClouds restored: {created.Count}."));
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex) { ed.WriteMessage("\nFPUNFOLDREPAIR: "+ex.ErrorStatus); }
            catch (InvalidOperationException ex) { ed.WriteMessage("\n"+ex.Message); }
            finally
            {
                Acad.SetSystemVariable("UCSFOLLOW",follow);
                if (!committed)
                {
                    using var tr = db.TransactionManager.StartTransaction();
                    foreach (var id in created.Values)
                        if (Exists(id)) tr.GetObject(id,OpenMode.ForWrite).Erase();
                    tr.Commit();
                    ed.CurrentUserCoordinateSystem=ucs;
                    ed.SetCurrentView(view);
                }
            }
        }
    }
}
