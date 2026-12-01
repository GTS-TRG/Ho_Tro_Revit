using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace RfrSymbol2D
{
    // One-shot job runner (runs at Revit startup when job2d.tsv sits next to the DLL):
    //  1) builds 2D Generic Annotation symbol families from symbols.txt (geometry taken from the CAD legend)
    //  2) nests a symbol into each device family, hides 3D geometry in Plan/RCP, and for wall devices moves
    //     the family origin to the wall-contact face so the device protrudes from the wall
    //  3) optionally builds a test project and exports plan / RCP / 3D images
    public class App : IExternalApplication
    {
        string _dir; StreamWriter _log; bool _running; View _fpStd; View _fp200; double _modelScale = 100; string _annoTemplate, _projTemplate;
        const double MM = 1.0 / 304.8;

        public Result OnStartup(UIControlledApplication app)
        {
            _dir = Path.GetDirectoryName(typeof(App).Assembly.Location);
            // job2d.tsv = batch family processing (at startup); review.tsv = place families in a project (first idle, after the batch)
            bool batch = File.Exists(Path.Combine(_dir, "job2d.tsv")), review = File.Exists(Path.Combine(_dir, "review.tsv"));
            if (!batch && !review) return Result.Succeeded;
            if (batch) app.ControlledApplication.ApplicationInitialized += OnInit;
            if (review) app.Idling += OnIdlingReview;
            app.DialogBoxShowing += (s, e) => { if (_running) { _log?.WriteLine($"  [dialog auto-closed] {e.DialogId}"); try { e.OverrideResult(1); } catch { } } };
            return Result.Succeeded;
        }
        public Result OnShutdown(UIControlledApplication app) => Result.Succeeded;

        class OverwriteOpts : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = true; return true; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues) { source = FamilySource.Family; overwriteParameterValues = true; return true; }
        }

        // REVIEW <project.rvt> <plan view name> <family folder> <mapping.tsv>
        // Opens the project in the UI, lays out every RFR_T_* family on the plan's level (one undoable transaction, NOT saved)
        // and opens a review copy of the plan with the cut plane raised above the devices.
        void OnIdlingReview(object sender, IdlingEventArgs e)
        {
            var uiapp = (UIApplication)sender;
            if (File.Exists(Path.Combine(_dir, "job2d.tsv"))) return; // batch still running: wait for a later idle
            uiapp.Idling -= OnIdlingReview;
            string jobPath = Path.Combine(_dir, "review.tsv");
            var r = File.ReadAllLines(jobPath, Encoding.UTF8).First(l => l.StartsWith("REVIEW\t")).Split('\t');
            string rvt = r[1], viewName = r[2], famDir = r[3], mapPath = r[4];
            const string TAG = "RFR_DUYET_2D";
            using (_log = new StreamWriter(Path.Combine(_dir, "review_log.txt"), false, Encoding.UTF8) { AutoFlush = true })
            {
                _running = true;
                uiapp.Application.FailuresProcessing += OnFailures;
                try
                {
                    var uidoc = uiapp.OpenAndActivateDocument(rvt);
                    var doc = uidoc.Document;
                    var view = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                        .First(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.Name == viewName);
                    var level = view.GenLevel;
                    _log.WriteLine($"Project: {doc.Title} | view: {view.Name} | level: {level.Name}");
                    var mount = File.ReadAllLines(mapPath, Encoding.UTF8).Where(l => l.Trim().Length > 0 && !l.StartsWith("#"))
                        .Select(l => l.Split('\t')).ToDictionary(c => c[0], c => c[2] == "none" ? "ceiling" : "wall");
                    var files = Directory.GetFiles(famDir, "RFR_T_*.rfa").Where(f => !Path.GetFileName(f).Contains("_GA_") && !System.Text.RegularExpressions.Regex.IsMatch(f, @"\.\d{4}\.rfa$")).OrderBy(f => f).ToList();

                    // ---- placement slots on the real wall faces of the linked models at this level ----
                    double zTest = level.ProjectElevation + 1500 * MM;
                    var walls = new List<(XYZ a, XYZ b, double len, List<(XYZ o, XYZ n)> faces)>();
                    foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
                    {
                        var ld = li.GetLinkDocument(); if (ld == null) continue;
                        var tr = li.GetTotalTransform(); int n0 = walls.Count;
                        foreach (var w in new FilteredElementCollector(ld).OfClass(typeof(Wall)).Cast<Wall>())
                        {
                            try
                            {
                                if (w.WallType.Kind != WallKind.Basic || !(w.Location is LocationCurve lc) || !(lc.Curve is Line ln)) continue;
                                var bb = w.get_BoundingBox(null); if (bb == null) continue;
                                double z0 = tr.OfPoint(bb.Min).Z, z1 = tr.OfPoint(bb.Max).Z;
                                if (z0 > zTest || z1 < zTest) continue;
                                var a = tr.OfPoint(ln.GetEndPoint(0)); var b = tr.OfPoint(ln.GetEndPoint(1));
                                a = new XYZ(a.X, a.Y, 0); b = new XYZ(b.X, b.Y, 0);
                                double len = a.DistanceTo(b); if (len < 6000 * MM || w.Width < 90 * MM) continue;
                                // true side faces from the wall geometry (independent of the Location Line setting)
                                var faces = new List<(XYZ o, XYZ n)>();
                                foreach (var sl in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
                                    foreach (var sref in HostObjectUtils.GetSideFaces(w, sl))
                                        if (w.GetGeometryObjectFromReference(sref) is PlanarFace pf)
                                        {
                                            var o = tr.OfPoint(pf.Origin); var nn = tr.OfVector(pf.FaceNormal); nn = new XYZ(nn.X, nn.Y, 0);
                                            if (nn.GetLength() > 0.5) faces.Add((new XYZ(o.X, o.Y, 0), nn.Normalize()));
                                        }
                                if (faces.Count == 0) continue;
                                walls.Add((a, b, len, faces));
                            }
                            catch { }
                        }
                        _log.WriteLine($"Link '{li.Name}': {walls.Count - n0} usable wall(s) at {level.Name}");
                    }
                    if (walls.Count == 0) throw new Exception("no linked walls found at this level - nothing placed");
                    double sw = walls.Sum(x => x.len);
                    var centroid = new XYZ(walls.Sum(x => (x.a.X + x.b.X) / 2 * x.len) / sw, walls.Sum(x => (x.a.Y + x.b.Y) / 2 * x.len) / sw, 0);
                    // a point is inside a wall when it is behind all of that wall's side faces and within its length
                    bool InsideWall((XYZ a, XYZ b, double len, List<(XYZ o, XYZ n)> faces) w, XYZ q)
                    {
                        var d = (w.b - w.a).Normalize(); double t = (q - w.a).DotProduct(d);
                        if (t < -50 * MM || t > w.len + 50 * MM) return false;
                        return w.faces.All(f => (q - f.o).DotProduct(f.n) < 5 * MM);
                    }
                    var slots = new List<(XYZ p, XYZ n)>(); int covered = 0;
                    foreach (var w in walls.OrderByDescending(x => x.len))
                    {
                        var dir = (w.b - w.a).Normalize(); var mid = (w.a + w.b) / 2;
                        // room-side face = the face whose outward normal points towards the building centre
                        var f = w.faces.OrderByDescending(x => x.n.DotProduct((centroid - mid).Normalize())).First();
                        for (double s = 1500 * MM; s < w.len - 1500 * MM; s += 3000 * MM)
                        {
                            var basePt = w.a + dir * s;
                            var p = basePt + f.n * (f.o - basePt).DotProduct(f.n); // project onto the face plane
                            // skip faces hidden behind another wall built against them (e.g. lining wall in front of a diaphragm wall)
                            var probe = p + f.n * 60 * MM;
                            if (walls.Any(o => !ReferenceEquals(o.faces, w.faces) && InsideWall(o, probe))) { covered++; continue; }
                            if (slots.Any(x => x.p.DistanceTo(p) < 1500 * MM)) continue;
                            slots.Add((p, f.n));
                        }
                        if (slots.Count > files.Count + 20) break;
                    }
                    _log.WriteLine($"Usable walls: {walls.Count}, slots: {slots.Count}, skipped {covered} covered face position(s)");

                    // ---- rooms (linked architecture) and MEP spaces (this project) at this level ----
                    // wall devices go on a room's wall boundary (finish face, facing into the room), ceiling devices inside the room
                    var spaces = new List<(string name, double area, XYZ loc, Func<XYZ, bool> inside, List<(XYZ a, XYZ b)> segs)>();
                    var sbo = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
                    void Collect(Document sd, Transform tr, IEnumerable<SpatialElement> els)
                    {
                        var inv = tr.Inverse;
                        foreach (var se in els)
                        {
                            try
                            {
                                if (se.Area < 6 / 0.09290304 || !(se.Location is LocationPoint lp)) continue;
                                var hp = tr.OfPoint(lp.Point);
                                if (Math.Abs(hp.Z - level.ProjectElevation) > 1500 * MM) continue;
                                var segs = new List<(XYZ a, XYZ b)>();
                                foreach (var loop in se.GetBoundarySegments(sbo) ?? new List<IList<BoundarySegment>>())
                                    foreach (var s in loop)
                                    {
                                        var be = sd.GetElement(s.ElementId);
                                        if (!(be is Wall) && !(be is RevitLinkInstance)) continue; // walls only (no room separation lines)
                                        if (!(s.GetCurve() is Line sl) || sl.Length < 1200 * MM) continue;
                                        var a = tr.OfPoint(sl.GetEndPoint(0)); var b = tr.OfPoint(sl.GetEndPoint(1));
                                        segs.Add((new XYZ(a.X, a.Y, 0), new XYZ(b.X, b.Y, 0)));
                                    }
                                double zIn = lp.Point.Z + 1000 * MM;
                                Func<XYZ, bool> inside = q =>
                                {
                                    var lq = inv.OfPoint(new XYZ(q.X, q.Y, 0)); lq = new XYZ(lq.X, lq.Y, zIn);
                                    try
                                    {
                                        if (se is Autodesk.Revit.DB.Architecture.Room rm) return rm.IsPointInRoom(lq);
                                        if (se is Autodesk.Revit.DB.Mechanical.Space sp2) return sp2.IsPointInSpace(lq);
                                    }
                                    catch { }
                                    return false;
                                };
                                spaces.Add((se.Name, se.Area, new XYZ(hp.X, hp.Y, 0), inside, segs));
                            }
                            catch { }
                        }
                    }
                    foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
                    {
                        var ld = li.GetLinkDocument(); if (ld == null) continue;
                        Collect(ld, li.GetTotalTransform(), new FilteredElementCollector(ld).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<SpatialElement>());
                    }
                    Collect(doc, Transform.Identity, new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_MEPSpaces).WhereElementIsNotElementType().OfType<SpatialElement>());
                    spaces = spaces.OrderByDescending(x => x.area).ToList();
                    _log.WriteLine($"Rooms/spaces at {level.Name}: {spaces.Count} (with wall boundaries: {spaces.Count(x => x.segs.Count > 0)})");

                    int nWall = files.Count(f => mount.TryGetValue(Path.GetFileNameWithoutExtension(f), out var mw) && mw == "wall");
                    int nCeil = files.Count - nWall;
                    var roomWall = new List<(XYZ p, XYZ n, string room)>(); var roomCeil = new List<(XYZ p, string room)>();
                    var wr = spaces.Where(x => x.segs.Count > 0).ToList();
                    for (int k = 0; k < nWall && wr.Count > 0; k++)
                    {
                        var rm = wr[k % wr.Count]; int j = k / wr.Count;
                        var sg = rm.segs[j % rm.segs.Count]; double fr = (j / rm.segs.Count) % 2 == 0 ? 0.5 : 0.25;
                        var d = (sg.b - sg.a).Normalize(); var p = sg.a + (sg.b - sg.a) * fr; var n = new XYZ(-d.Y, d.X, 0);
                        if (!rm.inside(p + n * 300 * MM)) n = -n; // must face into the room
                        roomWall.Add((p, n, rm.name));
                    }
                    var offs = new[] { (0.0, 0.0), (1.8, 0.0), (-1.8, 0.0), (0.0, 1.8), (0.0, -1.8), (1.8, 1.8), (-1.8, -1.8), (1.8, -1.8), (-1.8, 1.8) };
                    for (int k = 0; k < nCeil && spaces.Count > 0; k++)
                    {
                        var rm = spaces[(k + nWall) % spaces.Count]; int j = (k + nWall) / spaces.Count;
                        XYZ best = rm.loc;
                        for (int o = j; o < offs.Length + j; o++)
                        {
                            var q = rm.loc + new XYZ(offs[o % offs.Length].Item1 * 1000 * MM, offs[o % offs.Length].Item2 * 1000 * MM, 0);
                            if (rm.inside(q)) { best = q; break; }
                        }
                        roomCeil.Add((best, rm.name));
                    }
                    _log.WriteLine($"Room-based positions: wall {roomWall.Count}/{nWall}, ceiling {roomCeil.Count}/{nCeil}");

                    ViewPlan review;
                    var placed = new List<string>(); var failed = new List<string>();
                    using (var t = new Transaction(doc, "RFR - Preview family 2D (" + viewName + ")"))
                    {
                        t.Start();
                        review = (ViewPlan)doc.GetElement(view.Duplicate(ViewDuplicateOption.Duplicate));
                        try { review.Name = viewName + " - PREVIEW FAMILY 2D"; } catch { }
                        try
                        {
                            if (review.ViewTemplateId != ElementId.InvalidElementId) review.ViewTemplateId = ElementId.InvalidElementId;
                            review.Scale = 100;
                            var vr = review.GetViewRange();
                            vr.SetLevelId(PlanViewPlane.TopClipPlane, level.Id); vr.SetOffset(PlanViewPlane.TopClipPlane, 4000 * MM);
                            vr.SetLevelId(PlanViewPlane.CutPlane, level.Id); vr.SetOffset(PlanViewPlane.CutPlane, 3000 * MM);
                            review.SetViewRange(vr);
                            _log.WriteLine("Preview view: 1:100, cut plane 3000, top 4000 above " + level.Name);
                        }
                        catch (Exception ex) { _log.WriteLine("View range not changed: " + ex.Message); }
                        var baseTnt = (TextNoteType)doc.GetElement(new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).FirstElementId());
                        var tnt = (TextNoteType)baseTnt.Duplicate("RFR_Preview_2mm_" + DateTime.Now.ToString("HHmmss"));
                        tnt.get_Parameter(BuiltInParameter.TEXT_SIZE).Set(2.0 * MM);
                        var opts = new OverwriteOpts();
                        var wallFiles = files.Where(f => mount.TryGetValue(Path.GetFileNameWithoutExtension(f), out var mm0) && mm0 == "wall").ToList();
                        var ceilFiles = files.Except(wallFiles).ToList();
                        var order = wallFiles.Concat(ceilFiles).ToList();
                        var legend = new StringBuilder("FAMILY PREVIEW - " + viewName + "\n");
                        bool byRoom = roomWall.Count == wallFiles.Count && roomCeil.Count == ceilFiles.Count;
                        _log.WriteLine(byRoom ? "Placement: by rooms/spaces" : "Placement: along walls (rooms/spaces not usable)");
                        for (int i = 0; i < order.Count && (byRoom || i < slots.Count); i++)
                        {
                            string name = Path.GetFileNameWithoutExtension(order[i]);
                            bool isWall = i < wallFiles.Count;
                            XYZ p, n, pt; string roomName = "";
                            if (byRoom)
                            {
                                if (isWall) { (p, n, roomName) = roomWall[i]; pt = p; }
                                else { (p, roomName) = roomCeil[i - wallFiles.Count]; n = XYZ.BasisY; pt = p; }
                            }
                            else { (p, n) = slots[i]; pt = isWall ? p : p + n * 3000 * MM; }
                            try
                            {
                                doc.LoadFamily(order[i], opts, out Family fam);
                                fam ??= new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().First(f => f.Name == name);
                                var fs = (FamilySymbol)doc.GetElement(fam.GetFamilySymbolIds().First());
                                if (!fs.IsActive) { fs.Activate(); doc.Regenerate(); }
                                var fi = doc.Create.NewFamilyInstance(pt, fs, level, StructuralType.NonStructural);
                                var ep = fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM);
                                if (ep != null && !ep.IsReadOnly) ep.Set((isWall ? 1500 : 2800) * MM);
                                fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(TAG);
                                if (isWall)
                                {
                                    // family front is -Y: turn it so the front faces the room (normal n)
                                    double ang = Math.Atan2(n.Y, n.X) + Math.PI / 2;
                                    if (Math.Abs(ang) > 1e-6) ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateBound(pt, pt + XYZ.BasisZ), ang);
                                }
                                TextNote.Create(doc, review.Id, pt + n * 700 * MM + new XYZ(200 * MM, 0, 0), (i + 1).ToString(), tnt.Id);
                                legend.AppendLine($"{i + 1}. {name.Replace("RFR_T_", "")} [{(isWall ? "wall" : "ceiling")}]{(roomName.Length > 0 ? " - " + roomName : "")}");
                                placed.Add(name);
                            }
                            catch (Exception ex) { failed.Add($"{name}: {ex.Message}"); }
                        }
                        if (!byRoom && order.Count > slots.Count) failed.Add($"not enough wall length: {order.Count - slots.Count} famil(ies) not placed");
                        // legend to the left of the building
                        double lx = walls.Min(w => Math.Min(w.a.X, w.b.X)) - 30000 * MM, ly = walls.Max(w => Math.Max(w.a.Y, w.b.Y));
                        TextNote.Create(doc, review.Id, new XYZ(lx, ly, 0), legend.ToString(), tnt.Id);
                        var st = t.Commit();
                        _log.WriteLine("Transaction: " + st);
                    }
                    _log.WriteLine($"Placed {placed.Count} / {files.Count}");
                    foreach (var f in failed) _log.WriteLine("FAIL " + f);
                    try { uidoc.ActiveView = review; } catch (Exception ex) { _log.WriteLine("view switch: " + ex.Message); }
                }
                catch (Exception ex) { _log.WriteLine("FATAL " + ex); }
                uiapp.Application.FailuresProcessing -= OnFailures;
                _running = false;
                _log.WriteLine("DONE");
            }
            File.Move(jobPath, jobPath + ".done", true);
        }

        void OnFailures(object sender, FailuresProcessingEventArgs e)
        {
            var fa = e.GetFailuresAccessor();
            bool resolved = false;
            foreach (var m in fa.GetFailureMessages())
            {
                if (m.GetSeverity() == FailureSeverity.Warning) { fa.DeleteWarning(m); continue; }
                // errors (e.g. "Can't keep elements joined") would roll the whole transaction back: apply Revit's own fix
                if (m.HasResolutions()) { fa.ResolveFailure(m); resolved = true; _log?.WriteLine($"  [failure resolved] {m.GetDescriptionText()}"); }
                else _log?.WriteLine($"  [failure UNRESOLVED] {m.GetDescriptionText()}");
            }
            e.SetProcessingResult(resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue);
        }

        class Sym { public string Name; public double Tx, Ty, Rot, Scale; public List<string[]> Items = new List<string[]>(); }

        static double D(string s) => double.Parse(s, CultureInfo.InvariantCulture);

        void OnInit(object sender, ApplicationInitializedEventArgs e)
        {
            var app = (Application)sender;
            string jobPath = Path.Combine(_dir, "job2d.tsv");
            var job = File.ReadAllLines(jobPath, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith("#")).Select(l => l.Split('\t')).ToList();
            string V(string k) => job.First(r => r[0] == k)[1];
            using (_log = new StreamWriter(Path.Combine(_dir, "log2d.txt"), false, Encoding.UTF8) { AutoFlush = true })
            {
                _running = true;
                app.FailuresProcessing += OnFailures;
                try
                {
                    // DELTYPE <family.rfa> <type name>
                    foreach (var r in job.Where(r => r[0] == "DELTYPE"))
                    {
                        try
                        {
                            var d = app.OpenDocumentFile(r[1]); var fm = d.FamilyManager;
                            using (var t = new Transaction(d, "Delete type")) { t.Start(); var ft = fm.Types.Cast<FamilyType>().FirstOrDefault(x => x.Name == r[2]); if (ft != null) { fm.CurrentType = ft; fm.DeleteCurrentType(); } t.Commit(); }
                            _log.WriteLine($"--- DELTYPE {Path.GetFileName(r[1])} '{r[2]}' -> types now: " + string.Join(" | ", fm.Types.Cast<FamilyType>().Select(x => x.Name)));
                            d.Save(new SaveOptions()); d.Close(false);
                        }
                        catch (Exception ex) { _log.WriteLine($"DELTYPE FAIL {Path.GetFileName(r[1])}: {ex.Message}"); }
                    }
                    // RENAMETYPE <family.rfa> <old>=<new>=<model code>;...  (model code is written to the type's Model parameter)
                    foreach (var r in job.Where(r => r[0] == "RENAMETYPE"))
                    {
                        try { RenameTypes(app, r[1], r[2]); } catch (Exception ex) { _log.WriteLine($"RENAMETYPE FAIL: {ex.Message}"); }
                    }
                    // NEST3D jobs without symbol work run right away; with symbol work they run after the FAMILY step
                    if (!job.Any(r => r[0] == "SYMBOLS")) RunNest(app, job);
                    foreach (var r in job.Where(r => r[0] == "CLEAN3D"))
                    {
                        try { Clean3D(app, r[1], r[2], r[3], r[4], r[5]); } catch (Exception ex) { _log.WriteLine($"CLEAN3D FAIL {Path.GetFileName(r[1])}: {ex}"); }
                    }
                    foreach (var r in job.Where(r => r[0] == "INSPECT"))
                    {
                        try { Inspect(app, r[1], r[2]); } catch (Exception ex) { _log.WriteLine($"INSPECT FAIL {Path.GetFileName(r[1])}: {ex.Message}"); }
                    }
                    if (!job.Any(r => r[0] == "SYMBOLS")) throw new Exception("no symbol work in this job");
                    var syms = ParseSymbols(V("SYMBOLS")).ToDictionary(s => s.Name);
                    // symbols are drawn in model units: paper size x MODELSCALE (fixed size, does not follow the view scale)
                    _modelScale = D(job.FirstOrDefault(r => r[0] == "MODELSCALE")?[1] ?? "100");
                    _annoTemplate = V("ANNOTEMPLATE"); _projTemplate = V("PROJTEMPLATE");
                    foreach (var r in job.Where(r => r[0] == "OMNI3D"))
                    {
                        try { BuildOmni3D(app, r[1]); } catch (Exception ex) { _log.WriteLine($"OMNI3D FAIL: {ex}"); }
                    }
                    foreach (var r in job.Where(r => r[0] == "DIAG"))
                    {
                        try { Diag(app, r[1]); } catch (Exception ex) { _log.WriteLine($"DIAG FAIL {r[1]}: {ex.Message}"); }
                    }
                    var devices = new List<(string path, string mount)>();
                    foreach (var r in job.Where(r => r[0] == "FAMILY"))
                    {
                        // 5th column "skip": already processed, only include it in the test project
                        if (r.Length > 4 && r[4] == "skip") { devices.Add((r[1], r[3])); continue; }
                        try { ProcessDevice(app, r[1], syms[r[2]], r[3]); devices.Add((r[1], r[3])); _log.WriteLine($"DEVICE OK {Path.GetFileName(r[1])}"); }
                        catch (Exception ex) { _log.WriteLine($"DEVICE FAIL {Path.GetFileName(r[1])}: {ex}"); }
                    }
                    RunNest(app, job);
                    var test = job.FirstOrDefault(r => r[0] == "TEST");
                    if (test != null)
                    {
                        try { BuildTest(app, V("PROJTEMPLATE"), test[1], test[2], devices); _log.WriteLine("TEST OK"); }
                        catch (Exception ex) { _log.WriteLine($"TEST FAIL: {ex}"); }
                    }
                }
                catch (Exception ex) { _log.WriteLine($"FATAL {ex}"); }
                app.FailuresProcessing -= OnFailures;
                _running = false;
                _log.WriteLine("DONE");
            }
            File.Move(jobPath, jobPath + ".done", true);
        }

        List<Sym> ParseSymbols(string path)
        {
            var list = new List<Sym>(); Sym cur = null;
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var l = raw.Trim(); if (l.Length == 0 || l.StartsWith("#")) continue;
                var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p[0] == "SYMBOL") { cur = new Sym { Name = p[1] }; list.Add(cur); }
                else if (p[0] == "XFORM") { cur.Tx = D(p[1]); cur.Ty = D(p[2]); cur.Rot = D(p[3]); cur.Scale = D(p[4]); }
                else if (p[0] == "END") cur = null;
                else if (p[0] == "T") cur.Items.Add(new[] { "T", p[1], p[2], p[3], p[4], string.Join(" ", p.Skip(5)) });
                else cur.Items.Add(p);
            }
            return list;
        }

        // raw DXF point -> paper-mm point -> feet XYZ
        XYZ Pt(Sym s, double x, double y)
        {
            double a = s.Rot * Math.PI / 180, X = x + s.Tx, Y = y + s.Ty;
            double rx = X * Math.Cos(a) - Y * Math.Sin(a), ry = X * Math.Sin(a) + Y * Math.Cos(a);
            return new XYZ(rx * s.Scale * _modelScale * MM, ry * s.Scale * _modelScale * MM, 0);
        }
        List<XYZ> Poly(Sym s, string[] p) { var r = new List<XYZ>(); for (int i = 1; i + 1 < p.Length; i += 2) r.Add(Pt(s, D(p[i]), D(p[i + 1]))); return r; }
        static CurveLoop LoopOf(List<XYZ> pts) { var cl = new CurveLoop(); for (int i = 0; i < pts.Count; i++) cl.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count])); return cl; }
        static CurveLoop CircleLoop(XYZ c, double r) { var cl = new CurveLoop(); cl.Append(Arc.Create(c, r, 0, Math.PI, XYZ.BasisX, XYZ.BasisY)); cl.Append(Arc.Create(c, r, Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY)); return cl; }

        string BuildSymbol(Application app, string template, Sym s, string dir)
        {
            var doc = app.NewFamilyDocument(template);
            var allViews = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().ToList();
            _log.WriteLine("  template views: " + string.Join(", ", allViews.Select(v => $"{v.Name}[{v.ViewType}{(v.IsTemplate ? ",tpl" : "")}]")));
            // the Generic Annotation family editor's drawing view is exposed by the API as a DrawingSheet named "Sheet"
            var skip = new[] { ViewType.ProjectBrowser, ViewType.SystemBrowser, ViewType.Internal, ViewType.Undefined, ViewType.Schedule };
            var view = allViews.First(v => !v.IsTemplate && !skip.Contains(v.ViewType));
            _log.WriteLine($"  symbol view: {view.Name} ({view.ViewType})");
            using (var t = new Transaction(doc, "Build symbol"))
            {
                t.Start();
                var notes = new FilteredElementCollector(doc).OfClass(typeof(TextNote)).ToElementIds();
                if (notes.Count > 0) { doc.Delete(notes); _log.WriteLine($"  removed {notes.Count} template note(s)"); }
                double sc = s.Scale * _modelScale * MM;
                // masks first so lines draw over them
                foreach (var it in s.Items.Where(i => i[0] == "MASKC" || i[0] == "MASKP"))
                {
                    var loop = it[0] == "MASKC" ? CircleLoop(Pt(s, D(it[1]), D(it[2])), D(it[3]) * sc) : LoopOf(Poly(s, it));
                    FilledRegion.CreateMaskingRegion(doc, view.Id, new List<CurveLoop> { loop });
                }
                ElementId solidType = null;
                foreach (var it in s.Items)
                {
                  try
                  {
                    switch (it[0])
                    {
                        case "L": doc.FamilyCreate.NewDetailCurve(view, Line.CreateBound(Pt(s, D(it[1]), D(it[2])), Pt(s, D(it[3]), D(it[4])))); break;
                        case "P": foreach (var c in LoopOf(Poly(s, it))) doc.FamilyCreate.NewDetailCurve(view, c); break;
                        case "C": doc.FamilyCreate.NewDetailCurve(view, Arc.Create(Pt(s, D(it[1]), D(it[2])), D(it[3]) * sc, 0, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY)); break;
                        case "A":
                            {
                                double a0 = (D(it[4]) + s.Rot) * Math.PI / 180, a1 = (D(it[5]) + s.Rot) * Math.PI / 180; if (a1 < a0) a1 += 2 * Math.PI;
                                doc.FamilyCreate.NewDetailCurve(view, Arc.Create(Pt(s, D(it[1]), D(it[2])), D(it[3]) * sc, a0, a1, XYZ.BasisX, XYZ.BasisY)); break;
                            }
                        case "FILLP":
                            {
                                solidType ??= SolidFillType(doc);
                                var pts = Poly(s, it);
                                // thin filled bars: widen to Revit's minimum edge length so the fill survives
                                double minEdge = doc.Application.ShortCurveTolerance * 1.05;
                                double x0 = pts.Min(p => p.X), x1 = pts.Max(p => p.X), y0 = pts.Min(p => p.Y), y1 = pts.Max(p => p.Y);
                                if (pts.Count == 4 && (x1 - x0 < minEdge || y1 - y0 < minEdge))
                                {
                                    double cx = (x0 + x1) / 2, cy = (y0 + y1) / 2, hx = Math.Max(x1 - x0, minEdge) / 2, hy = Math.Max(y1 - y0, minEdge) / 2;
                                    pts = new List<XYZ> { new XYZ(cx - hx, cy - hy, 0), new XYZ(cx + hx, cy - hy, 0), new XYZ(cx + hx, cy + hy, 0), new XYZ(cx - hx, cy + hy, 0) };
                                    _log.WriteLine($"  widened thin fill to {2 * hx / MM:0.00} x {2 * hy / MM:0.00} mm");
                                }
                                var loop = LoopOf(pts);
                                if (solidType != null) FilledRegion.Create(doc, solidType, view.Id, new List<CurveLoop> { loop });
                                else foreach (var c in loop) doc.FamilyCreate.NewDetailCurve(view, c);
                                break;
                            }
                        case "T":
                            {
                                // letters as solid filled outlines (real size, like the rest of the symbol)
                                solidType ??= SolidFillType(doc);
                                var loops = GlyphLoops(it[5], D(it[3]) * sc, D(it[4]), Pt(s, D(it[1]), D(it[2])), doc.Application.ShortCurveTolerance * 1.5);
                                FilledRegion.Create(doc, solidType, view.Id, loops);
                                break;
                            }
                    }
                  }
                  catch (Exception ex) { _log.WriteLine($"  SKIPPED item [{string.Join(" ", it.Take(4))}...]: {ex.Message}"); }
                }
                t.Commit();
            }
            string path = Path.Combine(dir, s.Name + ".rfa");
            doc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true, MaximumBackups = 1 });
            doc.Close(false);
            return path;
        }

        ElementId SolidFillType(Document doc)
        {
            var frt = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().FirstOrDefault();
            if (frt == null) { _log.WriteLine("  no FilledRegionType in template -> outline only"); return null; }
            var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
            var nt = (FilledRegionType)frt.Duplicate("RFR_Solid Black");
            if (solid != null) { nt.ForegroundPatternId = solid.Id; nt.ForegroundPatternColor = new Color(0, 0, 0); }
            nt.BackgroundPatternId = ElementId.InvalidElementId;
            return nt.Id;
        }

        // Draw the symbol straight into the device family's plan view: symbolic lines + solid filled regions.
        // These are model-sized (fixed size whatever the view scale) and only show in plan/RCP views.
        void DrawSymbol(Document doc, ViewPlan plan, Sym s, XYZ origin, bool flip = false)
        {
            var sp = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
            var o0 = new XYZ(origin.X, origin.Y, 0);
            var move = Transform.CreateTranslation(o0);
            if (flip) move = Transform.CreateRotationAtPoint(XYZ.BasisZ, Math.PI, o0).Multiply(move);
            double sc = s.Scale * _modelScale * MM;
            ElementId solid = null;
            int n = 0, skipped = 0; string lastErr = "";
            // very short connected CAD segments (dense curves) are merged until they reach Revit's minimum length
            double tol = doc.Application.ShortCurveTolerance * 1.05; XYZ cs = null, ce = null;
            void Flush() { if (cs != null && cs.DistanceTo(ce) >= tol) { doc.FamilyCreate.NewSymbolicCurve(Line.CreateBound(cs, ce), sp); n++; } cs = ce = null; }
            foreach (var it in s.Items)
            {
                try
                {
                    if (it[0] != "L") Flush();
                    switch (it[0])
                    {
                        case "L":
                            {
                                var a = move.OfPoint(Pt(s, D(it[1]), D(it[2]))); var b = move.OfPoint(Pt(s, D(it[3]), D(it[4])));
                                if (cs != null && ce.DistanceTo(a) < tol * 0.01)
                                {
                                    if (cs.DistanceTo(b) >= tol) { doc.FamilyCreate.NewSymbolicCurve(Line.CreateBound(cs, b), sp); n++; cs = ce = null; }
                                    else ce = b;
                                }
                                else
                                {
                                    Flush();
                                    if (a.DistanceTo(b) >= tol) { doc.FamilyCreate.NewSymbolicCurve(Line.CreateBound(a, b), sp); n++; }
                                    else { cs = a; ce = b; }
                                }
                                break;
                            }
                        case "P": foreach (var c in LoopOf(Poly(s, it))) { doc.FamilyCreate.NewSymbolicCurve(c.CreateTransformed(move), sp); n++; } break;
                        case "C": doc.FamilyCreate.NewSymbolicCurve(Arc.Create(Pt(s, D(it[1]), D(it[2])), D(it[3]) * sc, 0, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY).CreateTransformed(move), sp); n++; break;
                        case "A":
                            {
                                double a0 = (D(it[4]) + s.Rot) * Math.PI / 180, a1 = (D(it[5]) + s.Rot) * Math.PI / 180; if (a1 < a0) a1 += 2 * Math.PI;
                                doc.FamilyCreate.NewSymbolicCurve(Arc.Create(Pt(s, D(it[1]), D(it[2])), D(it[3]) * sc, a0, a1, XYZ.BasisX, XYZ.BasisY).CreateTransformed(move), sp); n++; break;
                            }
                        case "FILLP":
                            n += HatchFill(doc, sp, new List<List<XYZ>> { Poly(s, it).Select(p => move.OfPoint(p)).ToList() }); break;
                        case "T":
                            {
                                var ctr = move.OfPoint(Pt(s, D(it[1]), D(it[2])));
                                var loops = GlyphLoops(it[5], D(it[3]) * sc, D(it[4]), ctr, doc.Application.ShortCurveTolerance * 1.5);
                                var polys = loops.Select(l => l.Select(c => c.GetEndPoint(0)).ToList()).ToList();
                                // symbols turned 90 degrees keep their text inside the outline: turn the text too (180 stays upright)
                                if (Math.Abs(Math.Abs(s.Rot) - 90) < 1)
                                {
                                    var rt = Transform.CreateRotationAtPoint(XYZ.BasisZ, s.Rot * Math.PI / 180, ctr);
                                    polys = polys.Select(p => p.Select(q => rt.OfPoint(q)).ToList()).ToList();
                                }
                                n += HatchFill(doc, sp, polys); break;
                            }
                    }
                }
                catch (Exception ex) { skipped++; lastErr = $"[{it[0]}] {ex.Message.Split('\n')[0]}"; }
            }
            try { Flush(); } catch { }
            _log.WriteLine($"  drew symbol {s.Name}: {n} element(s), skipped {skipped} too-small item(s){(skipped > 0 ? " e.g. " + lastErr : "")}");
        }

        // Solid look with symbolic lines only (filled regions are not allowed in model families):
        // outline + even-odd scanlines spaced 0.12 mm on paper.
        int HatchFill(Document doc, SketchPlane sp, List<List<XYZ>> polys)
        {
            int n = 0; double tol = doc.Application.ShortCurveTolerance * 1.05;
            foreach (var poly in polys)
                for (int i = 0; i < poly.Count; i++)
                {
                    var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                    if (a.DistanceTo(b) >= tol) { doc.FamilyCreate.NewSymbolicCurve(Line.CreateBound(a, b), sp); n++; }
                }
            double step = 0.12 * _modelScale * MM;
            double y0 = polys.SelectMany(p => p).Min(p => p.Y), y1 = polys.SelectMany(p => p).Max(p => p.Y);
            for (double y = y0 + step / 2; y < y1; y += step)
            {
                var xs = new List<double>();
                foreach (var poly in polys)
                    for (int i = 0; i < poly.Count; i++)
                    {
                        var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                        if ((a.Y <= y && b.Y > y) || (b.Y <= y && a.Y > y)) xs.Add(a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                    }
                xs.Sort();
                for (int i = 0; i + 1 < xs.Count; i += 2)
                    if (xs[i + 1] - xs[i] >= tol) { doc.FamilyCreate.NewSymbolicCurve(Line.CreateBound(new XYZ(xs[i], y, 0), new XYZ(xs[i + 1], y, 0)), sp); n++; }
            }
            return n;
        }

        // text -> filled outline (text notes inside a model family are not shown in projects)
        static List<CurveLoop> GlyphLoops(string text, double height, double widthFactor, XYZ center, double minSeg)
        {
            var ft = new System.Windows.Media.FormattedText(text, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface("Arial"), 100, System.Windows.Media.Brushes.Black, 1.0);
            var pg = ft.BuildGeometry(new System.Windows.Point(0, 0)).GetFlattenedPathGeometry(0.4, System.Windows.Media.ToleranceType.Absolute);
            var b = pg.Bounds; double k = height / b.Height;
            double cx = b.X + b.Width / 2, cy = b.Y + b.Height / 2;
            XYZ P(System.Windows.Point p) => new XYZ(center.X + (p.X - cx) * k * widthFactor, center.Y - (p.Y - cy) * k, 0);
            var loops = new List<CurveLoop>();
            foreach (var fig in pg.Figures)
            {
                var pts = new List<XYZ> { P(fig.StartPoint) };
                foreach (var seg in fig.Segments)
                {
                    if (seg is System.Windows.Media.PolyLineSegment pl) foreach (var q in pl.Points) pts.Add(P(q));
                    else if (seg is System.Windows.Media.LineSegment ls) pts.Add(P(ls.Point));
                }
                var clean = new List<XYZ>();
                foreach (var p in pts) if (clean.Count == 0 || clean[^1].DistanceTo(p) >= minSeg) clean.Add(p);
                while (clean.Count > 2 && clean[^1].DistanceTo(clean[0]) < minSeg) clean.RemoveAt(clean.Count - 1);
                if (clean.Count >= 3) loops.Add(LoopOf(clean));
            }
            return loops;
        }

        ElementId SolidFillTypeInFamily(Document doc)
        {
            var existing = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
            var mine = existing.FirstOrDefault(f => f.Name == "RFR_Solid Black");
            if (mine != null) return mine.Id;
            FilledRegionType baseType = existing.FirstOrDefault();
            if (baseType == null)
            {
                // model family has no filled region type: copy one from a project document
                var src = doc.Application.NewProjectDocument(_projTemplate);
                var srcType = new FilteredElementCollector(src).OfClass(typeof(FilledRegionType)).FirstElementId();
                var ids = ElementTransformUtils.CopyElements(src, new List<ElementId> { srcType }, doc, Transform.Identity, new CopyPasteOptions());
                src.Close(false);
                baseType = (FilledRegionType)doc.GetElement(ids.First());
            }
            var nt = (FilledRegionType)baseType.Duplicate("RFR_Solid Black");
            var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
            if (solid == null) solid = FillPatternElement.Create(doc, new FillPattern("<Solid fill>", FillPatternTarget.Drafting, FillPatternHostOrientation.ToView));
            nt.ForegroundPatternId = solid.Id; nt.ForegroundPatternColor = new Color(0, 0, 0);
            nt.BackgroundPatternId = ElementId.InvalidElementId;
            return nt.Id;
        }

        void ProcessDevice(Application app, string path, Sym sym, string mount)
        {
            var doc = app.OpenDocumentFile(path);
            _log.WriteLine($"--- {Path.GetFileName(path)} [{doc.OwnerFamily.FamilyCategory?.Name}] mount={mount}");
            var plan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);
            if (plan == null) throw new Exception("no floor plan view in family");
            var forms = new FilteredElementCollector(doc).OfClass(typeof(GenericForm)).Cast<GenericForm>().ToList();
            var nested = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().ToList();
            var symCurves = new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Where(c => c.CurveElementType == CurveElementType.SymbolicCurve).ToList();
            var modelCurves = new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Where(c => c.CurveElementType == CurveElementType.ModelCurve).ToList();
            var imports = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();
            var detail = new FilteredElementCollector(doc, plan.Id).OfClass(typeof(CurveElement)).Cast<CurveElement>().Where(c => c.CurveElementType == CurveElementType.DetailCurve).ToList();
            _log.WriteLine($"  forms={forms.Count} nested={nested.Count} symbolicCurves={symCurves.Count} modelCurves={modelCurves.Count} imports={imports.Count} planDetailCurves={detail.Count}");
            foreach (var n in nested) _log.WriteLine($"  nested: {n.Symbol.FamilyName} : {n.Symbol.Name} [{n.Category?.Name}] view={(n.OwnerViewId == ElementId.InvalidElementId ? "-" : doc.GetElement(n.OwnerViewId)?.Name)}");

            using (var t = new Transaction(doc, "Add 2D symbol"))
            {
                t.Start();
                // remove old 2D annotation families (their instances go with them)
                var oldAnno = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                    .Where(f => f.FamilyCategory != null && f.FamilyCategory.Id.Value == (long)BuiltInCategory.OST_GenericAnnotation).ToList();
                foreach (var f in oldAnno) { _log.WriteLine($"  removed old annotation family: {f.Name}"); doc.Delete(f.Id); }
                // old 2D detail components placed in the family (e.g. 'EL_QUARTER BOX ANNOTATION_') show in plans too
                var oldDetail = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                    .Where(f => f.Category?.Id.Value == (long)BuiltInCategory.OST_DetailComponents).ToList();
                foreach (var f in oldDetail) { _log.WriteLine($"  removed old detail component: {f.Symbol.FamilyName}"); doc.Delete(f.Id); }
                // old plan linework
                var planSym = symCurves.Where(c => c.IsValidObject && c.SketchPlane != null && c.SketchPlane.GetPlane().Normal.IsAlmostEqualTo(XYZ.BasisZ) || (c.IsValidObject && c.SketchPlane != null && c.SketchPlane.GetPlane().Normal.IsAlmostEqualTo(-XYZ.BasisZ))).Select(c => c.Id).ToList();
                if (planSym.Count > 0) { doc.Delete(planSym); _log.WriteLine($"  removed {planSym.Count} old plan symbolic line(s)"); }
                if (detail.Count > 0) { doc.Delete(detail.Select(d => d.Id).ToList()); _log.WriteLine($"  removed {detail.Count} plan detail line(s)"); }

                // hide 3D in Plan/RCP
                foreach (var f in forms) { var v = f.GetVisibility(); v.IsShownInTopBottom = false; f.SetVisibility(v); }
                foreach (var c in modelCurves.OfType<ModelCurve>()) { try { var v = c.GetVisibility(); v.IsShownInTopBottom = false; c.SetVisibility(v); } catch (Exception ex) { _log.WriteLine($"  model curve vis: {ex.Message}"); } }
                foreach (var n in nested.Where(n => n.IsValidObject && n.OwnerViewId == ElementId.InvalidElementId))
                    _log.WriteLine($"  WARN nested 3D family still shows in plan (cannot change via API): {n.Symbol.FamilyName}");
                // CAD imported into a plan view = an old 2D symbol: remove it like the old annotation symbols
                foreach (var i in imports.Where(i => i.ViewSpecific && doc.GetElement(i.OwnerViewId) is ViewPlan).ToList())
                {
                    _log.WriteLine($"  removed old 2D CAD import from plan view '{doc.GetElement(i.OwnerViewId).Name}'");
                    doc.Delete(i.Id);
                }
                imports = imports.Where(i => i.IsValidObject && !i.ViewSpecific).ToList();
                foreach (var i in imports)
                {
                    // try to hide imported CAD in Plan/RCP the same way (API support differs by version: use reflection)
                    string res = "not supported";
                    try
                    {
                        var gm = i.GetType().GetMethod("GetVisibility"); var sm = i.GetType().GetMethod("SetVisibility");
                        if (gm != null && sm != null) { var v = (FamilyElementVisibility)gm.Invoke(i, null); v.IsShownInTopBottom = false; sm.Invoke(i, new object[] { v }); res = "hidden in plan"; }
                    }
                    catch (Exception ex) { res = ex.InnerException?.Message ?? ex.Message; }
                    _log.WriteLine($"  WARN imported CAD in family (3D is a CAD import): {res}");
                }

                // geometry extents (family coordinates)
                BoundingBoxXYZ bb = null;
                foreach (var el in forms.Cast<Element>().Concat(nested.Where(n => n.IsValidObject && n.OwnerViewId == ElementId.InvalidElementId)).Concat(imports).Concat(modelCurves))
                {
                    var b = el.get_BoundingBox(null); if (b == null) continue;
                    if (bb == null) bb = new BoundingBoxXYZ { Min = b.Min, Max = b.Max };
                    else { bb.Min = new XYZ(Math.Min(bb.Min.X, b.Min.X), Math.Min(bb.Min.Y, b.Min.Y), Math.Min(bb.Min.Z, b.Min.Z)); bb.Max = new XYZ(Math.Max(bb.Max.X, b.Max.X), Math.Max(bb.Max.Y, b.Max.Y), Math.Max(bb.Max.Z, b.Max.Z)); }
                }
                if (bb != null) _log.WriteLine($"  extents mm: X {bb.Min.X / MM:0}..{bb.Max.X / MM:0}  Y {bb.Min.Y / MM:0}..{bb.Max.Y / MM:0}  Z {bb.Min.Z / MM:0}..{bb.Max.Z / MM:0}");

                var refPlanes = new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();
                foreach (var rp in refPlanes) _log.WriteLine($"  refplane '{rp.Name}' normal={Fmt(rp.Normal)} at={Fmt(rp.BubbleEnd / MM)} origin={rp.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN)?.AsInteger()}");
                double ox = 0, oy = 0;
                var xPlane = refPlanes.FirstOrDefault(r => Math.Abs(r.Normal.X) > 0.99 && r.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN)?.AsInteger() == 1);
                var yPlane = refPlanes.FirstOrDefault(r => Math.Abs(r.Normal.Y) > 0.99 && r.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN)?.AsInteger() == 1);
                if (xPlane != null) ox = xPlane.BubbleEnd.X;
                if (yPlane != null) oy = yPlane.BubbleEnd.Y;

                bool flip = mount == "wall-";
                if (mount.StartsWith("wall") && bb != null && !refPlanes.Any(r => r.Name == "WallFace"))
                {
                    // template convention: Front view looks from -Y, so the device front is -Y and its back (wall side) is +Y.
                    // "wall-" = family modelled the other way round (back at -Y): use min Y and turn the symbol 180 degrees.
                    double back = flip ? bb.Min.Y : bb.Max.Y;
                    var rp = doc.FamilyCreate.NewReferencePlane(new XYZ(bb.Min.X - 0.5, back, 0), new XYZ(bb.Max.X + 0.5, back, 0), XYZ.BasisZ, plan);
                    rp.Name = "WallFace";
                    rp.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN).Set(1);
                    oy = back;
                    _log.WriteLine($"  origin moved to wall face: Y={back / MM:0} mm (device depth {(bb.Max.Y - bb.Min.Y) / MM:0} mm protrudes to -Y)");
                }

                DrawSymbol(doc, plan, sym, new XYZ(ox, oy, 0), flip);
                _log.WriteLine($"  symbol origin at ({ox / MM:0},{oy / MM:0})");
                var st = t.Commit();
                if (st != TransactionStatus.Committed) { doc.Close(false); throw new Exception($"changes rolled back by Revit ({st}) - family left unchanged"); }
            }
            // verify the result before saving
            int symCount = new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Count(c => c.CurveElementType == CurveElementType.SymbolicCurve);
            int annoLeft = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Count(f => f.Category?.Id.Value == (long)BuiltInCategory.OST_GenericAnnotation);
            _log.WriteLine($"  VERIFY symbolic lines={symCount} old annotations left={annoLeft}");
            if (symCount == 0) { doc.Close(false); throw new Exception("verify failed: no symbol lines"); }
            doc.Save(new SaveOptions());
            doc.Close(false);
        }

        // CenRF IBS omni ceiling antenna 698-3800 MHz: diameter 190 mm, height 100 mm, ABS radome RAL 9003.
        // Replaces the imported CAD "3D" with a native revolution: flat base disc against the ceiling (top at Z=0),
        // flared concave body tapering to a rounded tip 100 mm below. The plan symbol (symbolic lines) is kept.
        void RenameTypes(Application app, string path, string spec)
        {
            var doc = app.OpenDocumentFile(path);
            _log.WriteLine($"--- RENAMETYPE {Path.GetFileName(path)}");
            var fm = doc.FamilyManager;
            using (var t = new Transaction(doc, "Rename types"))
            {
                t.Start();
                var modelParam = fm.get_Parameter(BuiltInParameter.ALL_MODEL_MODEL);
                foreach (var item in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var c = item.Split('=');
                    var ft = fm.Types.Cast<FamilyType>().FirstOrDefault(x => x.Name == c[0]);
                    if (ft == null) { _log.WriteLine($"  type not found: {c[0]}"); continue; }
                    fm.CurrentType = ft;
                    if (c.Length > 2 && modelParam != null && modelParam.StorageType == StorageType.String)
                    {
                        if (modelParam.IsDeterminedByFormula) _log.WriteLine($"  Model is driven by formula '{modelParam.Formula}' - left as is");
                        else fm.Set(modelParam, c[2]);
                    }
                    fm.RenameCurrentType(c[1]);
                    _log.WriteLine($"  {c[0]} -> {c[1]}{(c.Length > 2 ? $" (Model = {c[2]})" : "")}");
                }
                t.Commit();
            }
            _log.WriteLine("  types now: " + string.Join(" | ", fm.Types.Cast<FamilyType>().Select(x => x.Name)));
            doc.Save(new SaveOptions());
            doc.Close(false);
        }

        void BuildOmni3D(Application app, string path)
        {
            var doc = app.OpenDocumentFile(path);
            _log.WriteLine($"--- OMNI3D {Path.GetFileName(path)}");
            using (var t = new Transaction(doc, "Omni antenna 3D"))
            {
                t.Start();
                var imports = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).ToElementIds();
                if (imports.Count > 0) { doc.Delete(imports); _log.WriteLine($"  removed {imports.Count} CAD import(s)"); }
                var mcurves = new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Where(c => c.CurveElementType == CurveElementType.ModelCurve).Select(c => c.Id).ToList();
                if (mcurves.Count > 0) { doc.Delete(mcurves); _log.WriteLine($"  removed {mcurves.Count} old model line(s)"); }
                var oldForms = new FilteredElementCollector(doc).OfClass(typeof(GenericForm)).ToElementIds();
                if (oldForms.Count > 0) { doc.Delete(oldForms); _log.WriteLine($"  removed {oldForms.Count} old form(s)"); }

                // half profile in the XZ plane (x = radius, z = height), mm
                var pts = new (double r, double z)[] { (0, 0), (95, 0), (95, -6), (88, -9), (74, -13), (58, -19), (44, -28), (33, -40), (26, -54), (22, -68), (20, -80) };
                XYZ P(double r, double z) => new XYZ(r * MM, 0, z * MM);
                var loop = new CurveArray();
                for (int i = 0; i + 1 < pts.Length; i++) loop.Append(Line.CreateBound(P(pts[i].r, pts[i].z), P(pts[i + 1].r, pts[i + 1].z)));
                // rounded tip: arc from (20,-80) through (11,-97) to the axis at (0,-100)
                loop.Append(Arc.Create(P(20, -80), P(0, -100), P(11, -97)));
                loop.Append(Line.CreateBound(P(0, -100), P(0, 0)));
                var prof = new CurveArrArray(); prof.Append(loop);
                var sp = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisY, XYZ.Zero));
                var axis = Line.CreateBound(XYZ.Zero, new XYZ(0, 0, -100 * MM));
                var rev = doc.FamilyCreate.NewRevolution(true, prof, sp, axis, 0, 2 * Math.PI);
                // N-female connector stub on top (above the ceiling line), cable side
                var cyl = new CurveArray(); var c0 = new XYZ(60 * MM, 0, 0);
                cyl.Append(Arc.Create(c0, 8 * MM, 0, Math.PI, XYZ.BasisX, XYZ.BasisY)); cyl.Append(Arc.Create(c0, 8 * MM, Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY));
                var cp = new CurveArrArray(); cp.Append(cyl);
                var spTop = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                var conn = doc.FamilyCreate.NewExtrusion(true, cp, spTop, 25 * MM);

                // material: ABS radome RAL 9003 signal white
                var matId = Material.Create(doc, "RFR_ABS_RAL9003_White");
                var mat = (Material)doc.GetElement(matId); mat.Color = new Color(236, 236, 231);
                var metalId = Material.Create(doc, "RFR_Metal_Connector"); ((Material)doc.GetElement(metalId)).Color = new Color(170, 170, 170);
                rev.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(matId);
                conn.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(metalId);
                // 3D only: hidden in plan / RCP (the 2D symbol shows there)
                foreach (GenericForm f in new GenericForm[] { rev, conn }) { var v = f.GetVisibility(); v.IsShownInTopBottom = false; f.SetVisibility(v); }
                var st = t.Commit();
                _log.WriteLine($"  revolution + connector created, transaction {st}");
            }
            var bb = new FilteredElementCollector(doc).OfClass(typeof(GenericForm)).Select(e => e.get_BoundingBox(null)).Where(b => b != null).ToList();
            if (bb.Count > 0) _log.WriteLine($"  extents mm: X {bb.Min(b => b.Min.X) / MM:0}..{bb.Max(b => b.Max.X) / MM:0} Y {bb.Min(b => b.Min.Y) / MM:0}..{bb.Max(b => b.Max.Y) / MM:0} Z {bb.Min(b => b.Min.Z) / MM:0}..{bb.Max(b => b.Max.Z) / MM:0}");
            int sym = new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Count(c => c.CurveElementType == CurveElementType.SymbolicCurve);
            int imp = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).GetElementCount();
            _log.WriteLine($"  VERIFY forms={bb.Count} symbolic lines kept={sym} imports left={imp}");
            doc.Save(new SaveOptions());
            doc.Close(false);
        }

        // list everything that can show in the family's plan views (what a project floor plan would display)
        void Diag(Application app, string path)
        {
            var doc = app.OpenDocumentFile(path);
            _log.WriteLine($"=== DIAG {Path.GetFileName(path)}");
            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
            _log.WriteLine("  views: " + string.Join(", ", views.Select(v => $"{v.Name}[{v.ViewType}]")));
            foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElements())
            {
                string cls = e.GetType().Name;
                if (cls is "ReferencePlane" or "SketchPlane" or "View" or "ViewPlan" or "ViewSection" or "View3D" or "Level" or "Family" or "FamilyParameter" or "Dimension"
                    || e.Category == null) continue;
                string extra = "";
                if (e is GenericForm gf) { var v = gf.GetVisibility(); extra = $" planVis={v.IsShownInTopBottom} visible={gf.IsSolid}"; }
                if (e is FamilyInstance fi) extra = $" family='{fi.Symbol.FamilyName}' cat={fi.Symbol.Category?.Name}";
                if (e is ModelText mt) extra = $" text='{mt.Text}'";
                if (e is TextNote tn) extra = $" text='{tn.Text}'";
                if (e is ImportInstance ii) extra = $" import viewSpecific={ii.ViewSpecific}";
                if (e is CurveElement ce) extra = $" curveType={ce.CurveElementType}";
                string owner = e.OwnerViewId != ElementId.InvalidElementId ? (doc.GetElement(e.OwnerViewId)?.Name + "/" + (doc.GetElement(e.OwnerViewId) as View)?.ViewType) : "-";
                _log.WriteLine($"  {cls} [{e.Category.Name}] view={owner}{extra}");
            }
            doc.Close(false);
        }

        static string Fmt(XYZ p) => $"({p.X:0.##},{p.Y:0.##},{p.Z:0.##})";
        static string BbMm(BoundingBoxXYZ b) => b == null ? "-" : $"X {b.Min.X / MM:0}..{b.Max.X / MM:0} Y {b.Min.Y / MM:0}..{b.Max.Y / MM:0} Z {b.Min.Z / MM:0}..{b.Max.Z / MM:0}";

        // NEST3D <target.rfa> <keep nested families, comma list or -> <src|type|wall/ceiling/free|x|y|z|rotDeg;...> <imgDir>
        void RunNest(Application app, List<string[]> job)
        {
            foreach (var r in job.Where(r => r[0] == "NEST3D"))
            {
                try { Nest3D(app, r[1], r[2], r[3], r[4]); } catch (Exception ex) { _log.WriteLine($"NEST3D FAIL {Path.GetFileName(r[1])}: {ex}"); }
            }
        }

        // bounding box of the solids that actually show in a view (hidden helper geometry ignored)
        static BoundingBoxXYZ VisibleSolidBox(Element e, View v)
        {
            var pts = new List<XYZ>();
            void Walk(GeometryElement g, Transform tr)
            {
                foreach (var o in g)
                {
                    if (o is Solid s && s.Volume > 1e-9) { var bb = s.GetBoundingBox(); foreach (var c in new[] { bb.Min, bb.Max }) pts.Add(tr.OfPoint(bb.Transform.OfPoint(c))); }
                    else if (o is GeometryInstance gi) Walk(gi.GetSymbolGeometry(), tr.Multiply(gi.Transform));
                }
            }
            try { var g = e.get_Geometry(new Options { View = v }); if (g != null) Walk(g, Transform.Identity); } catch { }
            if (pts.Count == 0) return null;
            return new BoundingBoxXYZ { Min = new XYZ(pts.Min(p => p.X), pts.Min(p => p.Y), pts.Min(p => p.Z)), Max = new XYZ(pts.Max(p => p.X), pts.Max(p => p.Y), pts.Max(p => p.Z)) };
        }

        static bool HasSolid(Element e)
        {
            try
            {
                var g = e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine });
                if (g == null) return false;
                foreach (var o in g)
                {
                    if (o is Solid s && s.Volume > 1e-9) return true;
                    if (o is GeometryInstance gi && gi.GetInstanceGeometry().Any(x => x is Solid s2 && s2.Volume > 1e-9)) return true;
                }
            }
            catch { }
            return false;
        }

        // Replaces a device family's old 3D (CAD imports, forms, nested models, model lines) with downloaded manufacturer models.
        // The plan symbol (symbolic lines), reference planes, types and origin stay. Nested models are hidden in plan/RCP.
        void Nest3D(Application app, string path, string keepList, string placements, string imgDir)
        {
            var keep = new HashSet<string>(keepList == "-" ? new string[0] : keepList.Split(','));
            var doc = app.OpenDocumentFile(path);
            string name = Path.GetFileNameWithoutExtension(path);
            _log.WriteLine($"=== NEST3D {name}");
            int symBefore = new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Count(c => c.CurveElementType == CurveElementType.SymbolicCurve);
            var placed = new List<FamilyInstance>();
            using (var t = new Transaction(doc, "RFR - replace 3D with manufacturer model"))
            {
                t.Start();
                // 1) remove old 3D
                var del = new List<(ElementId id, string what)>();
                foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElements())
                {
                    if (e is ReferencePlane || e is Dimension || e is View || e is Level || e is SketchPlane || e is ConnectorElement || e is ImageInstance || e is CurveElement) continue;
                    if (e is FamilyInstance fi) { if (!keep.Contains(fi.Symbol.FamilyName) && fi.Symbol.Family.FamilyCategory?.CategoryType == CategoryType.Model) del.Add((e.Id, "nested " + fi.Symbol.FamilyName)); continue; }
                    if (e is ImportInstance ii) { if (!ii.ViewSpecific) del.Add((e.Id, "CAD import")); continue; }
                    if (e is GenericForm || e is FreeFormElement || e is DirectShape) { del.Add((e.Id, e.GetType().Name)); continue; }
                    if (!e.ViewSpecific && HasSolid(e)) del.Add((e.Id, "solid " + e.GetType().Name + " [" + e.Category?.Name + "]"));
                }
                // mounting planes left by an earlier run
                foreach (var rp0 in new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().Where(r => r.Name.StartsWith("RFR_3D_Mount")).ToList())
                    del.Add((rp0.Id, "old mounting plane"));
                foreach (var g in del.GroupBy(d => d.what)) _log.WriteLine($"  delete {g.Count()} x {g.Key}");
                foreach (var d in del)
                {
                    var el = doc.GetElement(d.id); if (el == null) continue;
                    try { doc.Delete(d.id); continue; } catch { }
                    // locked CAD import: remove its CAD type instead, or at least make it invisible in projects
                    try { doc.Delete(el.GetTypeId()); _log.WriteLine($"  {d.what}: removed through its CAD type"); continue; } catch { }
                    var vis = el.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM);
                    if (vis != null && !vis.IsReadOnly) { vis.Set(0); _log.WriteLine($"  {d.what}: cannot be deleted - set Visible = off"); }
                    else _log.WriteLine($"  could not delete or hide {d.what}");
                }
                doc.Regenerate();
                var mc = new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Where(c => c.CurveElementType == CurveElementType.ModelCurve).Select(c => c.Id).ToList();
                foreach (var id in mc) { try { if (doc.GetElement(id) != null) doc.Delete(id); } catch { } }
                if (mc.Count > 0) _log.WriteLine($"  delete {mc.Count} free model line(s)");

                // 2) visibility code for "3D only, not in plan/RCP": read it from a temporary form
                int visCode = -1;
                {
                    var sq = new CurveArray(); XYZ o = new XYZ(-50, -50, 0); double s = 10 * MM;
                    sq.Append(Line.CreateBound(o, o + new XYZ(s, 0, 0))); sq.Append(Line.CreateBound(o + new XYZ(s, 0, 0), o + new XYZ(s, s, 0)));
                    sq.Append(Line.CreateBound(o + new XYZ(s, s, 0), o + new XYZ(0, s, 0))); sq.Append(Line.CreateBound(o + new XYZ(0, s, 0), o));
                    var ca = new CurveArrArray(); ca.Append(sq);
                    var tmp = doc.FamilyCreate.NewExtrusion(true, ca, SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero)), s);
                    var v = tmp.GetVisibility(); v.IsShownInTopBottom = false; tmp.SetVisibility(v);
                    visCode = tmp.get_Parameter(BuiltInParameter.GEOM_VISIBILITY_PARAM)?.AsInteger() ?? -1;
                    doc.Delete(tmp.Id);
                    _log.WriteLine($"  plan-hidden visibility code = {visCode}");
                }

                // 3) place the manufacturer models
                var wfPlane = new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().FirstOrDefault(r => r.Name == "WallFace");
                double wf = wfPlane != null ? wfPlane.BubbleEnd.Y : 0;
                var planView = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().First(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);
                var opts = new OverwriteOpts();
                foreach (var spec in placements.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = spec.Split('|');
                    string src = p[0], typeName = p[1], mode = p[2];
                    double x = D(p[3]) * MM, y = D(p[4]) * MM, z = D(p[5]) * MM, rot = D(p[6]) * Math.PI / 180;
                    doc.LoadFamily(src, opts, out Family fam);
                    fam ??= new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().First(f => f.Name == Path.GetFileNameWithoutExtension(src));
                    var syms = fam.GetFamilySymbolIds().Select(id => (FamilySymbol)doc.GetElement(id)).ToList();
                    var fs = syms.FirstOrDefault(s => s.Name.Trim() == typeName) ?? syms.First();
                    if (!fs.IsActive) fs.Activate();
                    doc.Regenerate();
                    FamilyInstance fi;
                    if (mode == "wall" || mode == "ceiling")
                    {
                        // face-based model on a mounting plane: wall face (model sticks out to -Y, room side)
                        // or ceiling plane Z=0 (model hangs down to -Z)
                        bool wallM = mode == "wall";
                        // wall mode: y = extra offset of the mounting plane into the wall (+Y), to close a gap left by the model's own back
                        double wm = wf + (wallM ? y : 0);
                        var rp = wallM
                            ? doc.FamilyCreate.NewReferencePlane(new XYZ(-300 * MM, wm, 0), new XYZ(300 * MM, wm, 0), XYZ.BasisZ, planView)
                            : doc.FamilyCreate.NewReferencePlane(new XYZ(-300 * MM, 0, 0), new XYZ(300 * MM, 0, 0), XYZ.BasisY, planView);
                        rp.Name = "RFR_3D_Mount_" + placed.Count;
                        var at = wallM ? new XYZ(x, wm, z) : new XYZ(x, y, 0);
                        var refDir = wallM ? new XYZ(Math.Cos(rot), 0, Math.Sin(rot)) : new XYZ(Math.Cos(rot), Math.Sin(rot), 0);
                        var want = wallM ? -XYZ.BasisY : -XYZ.BasisZ;
                        fi = doc.FamilyCreate.NewFamilyInstance(rp.GetReference(), at, refDir, fs);
                        doc.Regenerate();
                        if (fi.GetTransform().BasisZ.DotProduct(want) < 0)
                        {
                            doc.Delete(fi.Id); rp.Flip(); doc.Regenerate();
                            fi = doc.FamilyCreate.NewFamilyInstance(rp.GetReference(), at, refDir, fs);
                            doc.Regenerate();
                            _log.WriteLine("  mounting plane flipped so the model faces the room");
                        }
                        _log.WriteLine($"  model normal {Fmt(fi.GetTransform().BasisZ)} (wanted {Fmt(want)})");
                    }
                    else
                    {
                        try { fi = doc.FamilyCreate.NewFamilyInstance(new XYZ(x, y, z), fs, StructuralType.NonStructural); }
                        catch (Exception ex1)
                        {
                            _log.WriteLine($"  free placement fallback ({ex1.Message})");
                            var floor = new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().First(r => Math.Abs(Math.Abs(r.Normal.Z) - 1) < 1e-6 && Math.Abs(r.BubbleEnd.Z) < 1e-6);
                            fi = doc.FamilyCreate.NewFamilyInstance(floor.GetReference(), new XYZ(x, y, z), XYZ.BasisX, fs);
                        }
                        doc.Regenerate();
                        if (Math.Abs(rot) > 1e-9) ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateBound(new XYZ(x, y, z), new XYZ(x, y, z + 1)), rot);
                    }
                    placed.Add(fi);
                    _log.WriteLine($"  placed {fam.Name} : {fs.Name} ({mode}) :: {BbMm(fi.get_BoundingBox(null))}");
                }
                // 4) nested 3D (new and kept) hidden in plan/RCP
                foreach (var fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Where(f => f.Symbol.Family.FamilyCategory?.CategoryType == CategoryType.Model))
                {
                    var vp = fi.get_Parameter(BuiltInParameter.GEOM_VISIBILITY_PARAM);
                    if (vp != null && !vp.IsReadOnly && visCode > 0) { vp.Set(visCode); _log.WriteLine($"  {fi.Symbol.FamilyName}: hidden in plan/RCP"); }
                    else _log.WriteLine($"  {fi.Symbol.FamilyName}: visibility param not settable ({(vp == null ? "missing" : "read-only")})");
                }
                _log.WriteLine("  transaction " + t.Commit());
            }
            int symAfter = new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Count(c => c.CurveElementType == CurveElementType.SymbolicCurve);
            int imp = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().Count(i => !i.ViewSpecific);
            var bbs = placed.Where(f => f.IsValidObject).Select(f => f.get_BoundingBox(null)).Where(b => b != null).ToList();
            _log.WriteLine($"  VERIFY symbolic lines {symBefore} -> {symAfter}, CAD imports left {imp}, models placed {bbs.Count}");
            if (bbs.Count > 0) _log.WriteLine($"  NEW 3D EXTENTS mm: X {bbs.Min(b => b.Min.X) / MM:0}..{bbs.Max(b => b.Max.X) / MM:0} Y {bbs.Min(b => b.Min.Y) / MM:0}..{bbs.Max(b => b.Max.Y) / MM:0} Z {bbs.Min(b => b.Min.Z) / MM:0}..{bbs.Max(b => b.Max.Z) / MM:0}");
            ExportCheckImages(doc, name, imgDir);
            doc.Save(new SaveOptions());
            doc.Close(false);
        }

        // shaded 3D from front-left (front = -Y) + the floor plan, to check orientation and that no 3D shows in plan
        void ExportCheckImages(Document doc, string name, string imgDir)
        {
            try
            {
                var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(f => f.ViewFamily == ViewFamily.ThreeDimensional);
                View3D v3; ViewPlan fp;
                using (var t = new Transaction(doc, "check views"))
                {
                    t.Start();
                    v3 = vft != null ? View3D.CreateIsometric(doc, vft.Id) : new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().First(v => !v.IsTemplate);
                    if (v3.IsLocked) v3.Unlock();
                    v3.DisplayStyle = DisplayStyle.ShadingWithEdges; v3.DetailLevel = ViewDetailLevel.Fine;
                    v3.SetOrientation(new ViewOrientation3D(new XYZ(-10, -10, 10), new XYZ(1, 1, 2).Normalize(), new XYZ(1, 1, -1).Normalize()));
                    fp = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().First(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);
                    t.Commit();
                }
                foreach (var (v, tag) in new (View, string)[] { (v3, "3D"), (fp, "Plan") })
                {
                    var o = new ImageExportOptions { ExportRange = ExportRange.SetOfViews, FilePath = Path.Combine(imgDir, name + "_" + tag), HLRandWFViewsFileType = ImageFileType.PNG, ShadowViewsFileType = ImageFileType.PNG, ZoomType = ZoomFitType.FitToPage, PixelSize = 900, FitDirection = FitDirectionType.Horizontal };
                    o.SetViewsAndSheets(new List<ElementId> { v.Id });
                    doc.ExportImage(o);
                }
                // the temporary check view is not kept in the family
                using (var t = new Transaction(doc, "drop check view")) { t.Start(); if (vft != null) doc.Delete(v3.Id); t.Commit(); }
            }
            catch (Exception ex) { _log.WriteLine("  check image FAIL: " + ex.Message); }
        }

        // CLEAN3D <src.rfa> <dst.rfa> <type to keep> <extra name patterns to delete, comma list or -> <imgDir>
        // Makes a geometry-only copy of a downloaded model: one type, no coverage balloons / fields of view / annotations,
        // Yes/No "show" switches for such helpers turned off. Saved under a neutral name.
        void Clean3D(Application app, string src, string dst, string keepType, string extra, string imgDir)
        {
            var doc = app.OpenDocumentFile(src);
            string name = Path.GetFileNameWithoutExtension(dst);
            _log.WriteLine($"=== CLEAN3D {Path.GetFileName(src)} -> {Path.GetFileName(dst)}");
            var pats = new List<string> { "balloon", "field of view", "fov", "annotation", "coverage", "db", "cone", "tag", "label" };
            if (extra != "-") pats.AddRange(extra.ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries));
            bool Bad(string n) { n = n.ToLowerInvariant(); return pats.Any(p => p == "db" ? System.Text.RegularExpressions.Regex.IsMatch(n, @"\d+db\b") : n.Contains(p)); }
            var fm = doc.FamilyManager;
            using (var t = new Transaction(doc, "clean"))
            {
                t.Start();
                // keep one type
                var keepT = fm.Types.Cast<FamilyType>().FirstOrDefault(x => x.Name.Trim() == keepType) ?? fm.Types.Cast<FamilyType>().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Name));
                foreach (var ft in fm.Types.Cast<FamilyType>().ToList()) if (keepT != null && ft.Name != keepT.Name) { try { fm.CurrentType = ft; fm.DeleteCurrentType(); } catch { } }
                if (keepT != null) fm.CurrentType = fm.Types.Cast<FamilyType>().First(x => x.Name == keepT.Name);
                _log.WriteLine($"  type kept: '{fm.CurrentType?.Name}'");
                // switch off helper visibility switches
                foreach (FamilyParameter p in fm.Parameters)
                {
                    if (p.Definition.GetDataType() != SpecTypeId.Boolean.YesNo) continue;
                    string pn = p.Definition.Name;
                    bool helper = Bad(pn) || pn.ToLowerInvariant().Contains("view") || pn.ToLowerInvariant().Contains("show") || pn.ToLowerInvariant().Contains("symbol") || pn.ToLowerInvariant().Contains("2d");
                    int? cur = fm.CurrentType?.AsInteger(p);
                    if (helper && !p.IsDeterminedByFormula) { try { fm.Set(p, 0); } catch { } }
                    _log.WriteLine($"  yes/no '{pn}' = {cur}{(helper ? " -> 0" : "")}{(p.IsDeterminedByFormula ? " (formula)" : "")}");
                }
                // delete helper nested families and annotation
                foreach (var fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().ToList())
                {
                    if (!fi.IsValidObject) continue;
                    string fn = fi.Symbol.FamilyName; var cat = fi.Symbol.Family.FamilyCategory;
                    var b = fi.get_BoundingBox(null);
                    bool huge = b != null && (b.Max - b.Min).GetLength() > 3000 * MM;
                    bool anno = cat == null || cat.CategoryType != CategoryType.Model || cat.Id.Value == (long)BuiltInCategory.OST_DetailComponents;
                    if (Bad(fn) || huge || anno) { try { doc.Delete(fi.Id); _log.WriteLine($"  removed nested '{fn}'{(huge ? " (huge)" : "")}{(anno ? " (annotation)" : "")}"); } catch (Exception ex) { _log.WriteLine($"  cannot remove '{fn}': {ex.Message}"); } }
                    else _log.WriteLine($"  kept nested '{fn}' :: {BbMm(b)}");
                }
                // huge stand-alone solids (coverage shapes), not the template host slab
                foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElements().ToList())
                {
                    if (!e.IsValidObject || e.ViewSpecific || e is FamilyInstance || e is ReferencePlane || e is CurveElement || !HasSolid(e)) continue;
                    var b = e.get_BoundingBox(null); if (b == null) continue;
                    bool host = b.Max.Z <= 1e-6 && (b.Max.X - b.Min.X) > 500 * MM;
                    if (!host && (b.Max - b.Min).GetLength() > 3000 * MM) { try { doc.Delete(e.Id); _log.WriteLine($"  removed huge solid {e.GetType().Name} :: {BbMm(b)}"); } catch { } }
                }
                // a small "Visible" check: helper solids switched by an instance/type Visible parameter are already off above
                _log.WriteLine("  transaction " + t.Commit());
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            doc.SaveAs(dst, new SaveAsOptions { OverwriteExistingFile = true, MaximumBackups = 1 });
            doc.Close(false);
            Inspect(app, dst, imgDir);
        }

        // INSPECT <family.rfa> <imageDir>: category, hosting, types, 3D elements with extents (mm), named reference planes, shaded 3D image
        void Inspect(Application app, string path, string imgDir)
        {
            var doc = app.OpenDocumentFile(path);
            string name = Path.GetFileNameWithoutExtension(path);
            var fam = doc.OwnerFamily;
            _log.WriteLine($"=== INSPECT {name}");
            _log.WriteLine($"  category={fam.FamilyCategory?.Name} hostBehavior={fam.get_Parameter(BuiltInParameter.FAMILY_HOSTING_BEHAVIOR)?.AsValueString()} workPlaneBased={fam.get_Parameter(BuiltInParameter.FAMILY_WORK_PLANE_BASED)?.AsInteger()} alwaysVertical={fam.get_Parameter(BuiltInParameter.FAMILY_ALWAYS_VERTICAL)?.AsInteger()} shared={fam.get_Parameter(BuiltInParameter.FAMILY_SHARED)?.AsInteger()}");
            var fm = doc.FamilyManager;
            _log.WriteLine("  types: " + string.Join(" | ", fm.Types.Cast<FamilyType>().Select(x => x.Name)));
            _log.WriteLine("  params: " + string.Join(", ", fm.Parameters.Cast<FamilyParameter>().Select(p => p.Definition.Name + (p.IsInstance ? "(i)" : ""))));
            foreach (var rp in new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().Where(r => !string.IsNullOrEmpty(r.Name)))
                _log.WriteLine($"  refplane '{rp.Name}' bubble={Fmt(rp.BubbleEnd / MM)} normal={Fmt(rp.Normal)} origin={rp.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN)?.AsInteger()}");
            var geo = new List<BoundingBoxXYZ>();
            var counts = new Dictionary<string, int>();
            foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElements())
            {
                if (e.Category == null) continue;
                string cls = e.GetType().Name;
                if (e is CurveElement ce) cls = "Curve:" + ce.CurveElementType;
                counts[cls] = counts.TryGetValue(cls, out int n) ? n + 1 : 1;
                if (e is GenericForm || e is FamilyInstance || e is ImportInstance || e is FreeFormElement || e is DirectShape)
                {
                    var b = e.get_BoundingBox(null); if (b != null) geo.Add(b);
                    string extra = "";
                    if (e is GenericForm gf) { var v = gf.GetVisibility(); extra = $" planVis={v.IsShownInTopBottom} frontBack={v.IsShownInFrontBack} coarse={v.IsShownInCoarse} solid={gf.IsSolid} sub={gf.Subcategory?.Name}"; }
                    if (e is FamilyInstance fi) extra = $" family='{fi.Symbol.FamilyName}' cat={fi.Symbol.Category?.Name} facing={Fmt(fi.FacingOrientation)}";
                    _log.WriteLine($"  {e.GetType().Name} id={e.Id}{extra} :: {BbMm(b)}");
                }
            }
            _log.WriteLine("  counts: " + string.Join(", ", counts.Select(k => $"{k.Key}={k.Value}")));
            if (geo.Count > 0) _log.WriteLine($"  3D EXTENTS mm: X {geo.Min(b => b.Min.X) / MM:0}..{geo.Max(b => b.Max.X) / MM:0} Y {geo.Min(b => b.Min.Y) / MM:0}..{geo.Max(b => b.Max.Y) / MM:0} Z {geo.Min(b => b.Min.Z) / MM:0}..{geo.Max(b => b.Max.Z) / MM:0}");
            // real model extents (all solid-bearing elements except the sample host slab of face-based templates)
            var hostIds = new List<ElementId>();
            var solidBbs = new List<BoundingBoxXYZ>();
            foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElements())
            {
                if (e.ViewSpecific || e is ReferencePlane || e is CurveElement || !HasSolid(e)) continue;
                var b = e.get_BoundingBox(null); if (b == null) continue;
                if ((b.Max.X - b.Min.X) > 500 * MM && (b.Max.Y - b.Min.Y) > 500 * MM && b.Max.Z <= 1e-6 && b.Min.Z < -20 * MM) { hostIds.Add(e.Id); continue; }
                solidBbs.Add(b);
            }
            if (solidBbs.Count > 0) _log.WriteLine($"  SOLID EXTENTS mm (no host): X {solidBbs.Min(b => b.Min.X) / MM:0}..{solidBbs.Max(b => b.Max.X) / MM:0} Y {solidBbs.Min(b => b.Min.Y) / MM:0}..{solidBbs.Max(b => b.Max.Y) / MM:0} Z {solidBbs.Min(b => b.Min.Z) / MM:0}..{solidBbs.Max(b => b.Max.Z) / MM:0}  ({solidBbs.Count} solids, host slabs {hostIds.Count})");
            try
            {
                var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(f => f.ViewFamily == ViewFamily.ThreeDimensional);
                View3D v3;
                using (var t = new Transaction(doc, "img"))
                {
                    t.Start();
                    v3 = View3D.CreateIsometric(doc, vft.Id);
                    v3.DisplayStyle = DisplayStyle.ShadingWithEdges; v3.DetailLevel = ViewDetailLevel.Fine;
                    // look from front-left-above with -Y as the front
                    v3.SetOrientation(new ViewOrientation3D(new XYZ(-10, -10, 10), new XYZ(1, 1, 2).Normalize(), new XYZ(1, 1, -1).Normalize()));
                    if (hostIds.Count > 0) v3.HideElements(hostIds);
                    var small = solidBbs.Where(b => (b.Max - b.Min).GetLength() < 3000 * MM).ToList();
                    if (small.Count > 0)
                    {
                        double pad = 20 * MM;
                        v3.SetSectionBox(new BoundingBoxXYZ { Min = new XYZ(small.Min(b => b.Min.X) - pad, small.Min(b => b.Min.Y) - pad, small.Min(b => b.Min.Z) - pad), Max = new XYZ(small.Max(b => b.Max.X) + pad, small.Max(b => b.Max.Y) + pad, small.Max(b => b.Max.Z) + pad) });
                        try { v3.get_Parameter(BuiltInParameter.VIEWER_MODEL_CLIP_BOX_ACTIVE)?.Set(1); } catch { }
                    }
                    t.Commit();
                }
                var o = new ImageExportOptions { ExportRange = ExportRange.SetOfViews, FilePath = Path.Combine(imgDir, name), HLRandWFViewsFileType = ImageFileType.PNG, ShadowViewsFileType = ImageFileType.PNG, ZoomType = ZoomFitType.FitToPage, PixelSize = 700, FitDirection = FitDirectionType.Horizontal };
                o.SetViewsAndSheets(new List<ElementId> { v3.Id });
                doc.ExportImage(o);
            }
            catch (Exception ex) { _log.WriteLine("  image FAIL: " + ex.Message); }
            doc.Close(false);
        }

        void BuildTest(Application app, string rte, string rvtOut, string imgDir, List<(string path, string mount)> devices)
        {
            Directory.CreateDirectory(imgDir);
            var doc = app.NewProjectDocument(rte);
            ViewPlan fp, rcp; View3D v3;
            var wallChecks = new List<(FamilyInstance fi, double faceY, string name)>();
            using (var t = new Transaction(doc, "Test layout"))
            {
                t.Start();
                var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).First();
                                var wallDevs = devices.Where(d => d.mount.StartsWith("wall")).ToList();
                var freeDevs = devices.Where(d => !d.mount.StartsWith("wall")).ToList();
                const int perRow = 8; const double sx = 1500, rowGap = 4000, wallLen = perRow * sx + 1000;
                double hw = 0;
                var syms = new Dictionary<string, FamilySymbol>();
                foreach (var d in devices)
                {
                    doc.LoadFamily(d.path, out Family fam);
                    fam ??= new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().First(f => f.Name == Path.GetFileNameWithoutExtension(d.path));
                    var fs = (FamilySymbol)doc.GetElement(fam.GetFamilySymbolIds().First()); if (!fs.IsActive) fs.Activate();
                    syms[d.path] = fs;
                }
                // wall devices: one wall per row, devices on the room side (-Y) face
                int rowsW = (wallDevs.Count + perRow - 1) / perRow;
                for (int r = 0; r < rowsW; r++)
                {
                    double y = -r * rowGap * MM;
                    var w = Wall.Create(doc, Line.CreateBound(new XYZ(0, y, 0), new XYZ(wallLen * MM, y, 0)), level.Id, false);
                    hw = w.Width / 2;
                    for (int k = 0; k < perRow && r * perRow + k < wallDevs.Count; k++)
                    {
                        var d = wallDevs[r * perRow + k];
                        var p = new XYZ((1000 + k * sx) * MM, y - hw, 0);
                        var fi = doc.Create.NewFamilyInstance(p, syms[d.path], level, StructuralType.NonStructural);
                        fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)?.Set(1500 * MM);
                        wallChecks.Add((fi, y - hw, Path.GetFileNameWithoutExtension(d.path)));
                    }
                }
                // free (ceiling / floor / desk) devices: grid to the right
                for (int i = 0; i < freeDevs.Count; i++)
                {
                    var d = freeDevs[i];
                    var p = new XYZ((wallLen + 2000 + (i % perRow) * sx) * MM, (-1500 - (i / perRow) * 2000) * MM, 0);
                    var fi = doc.Create.NewFamilyInstance(p, syms[d.path], level, StructuralType.NonStructural);
                    fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)?.Set(2800 * MM);
                }
                fp = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().First(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id);
                rcp = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().First(v => !v.IsTemplate && v.ViewType == ViewType.CeilingPlan && v.GenLevel?.Id == level.Id);
                var range = fp.GetViewRange();
                range.SetOffset(PlanViewPlane.TopClipPlane, 4000 * MM);
                range.SetOffset(PlanViewPlane.CutPlane, 3000 * MM);
                fp.SetViewRange(range);
                fp.Name = "Level 1 - Cut 3000";
                foreach (var v in new[] { fp, rcp }) { v.Scale = 100; v.DetailLevel = ViewDetailLevel.Medium; }
                var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(f => f.ViewFamily == ViewFamily.ThreeDimensional);
                v3 = View3D.CreateIsometric(doc, vft.Id); v3.DetailLevel = ViewDetailLevel.Fine;
                v3.SetCategoryHidden(new ElementId(BuiltInCategory.OST_Levels), true);
                v3.DisplayStyle = DisplayStyle.ShadingWithEdges;
                t.Commit();
            }
            // automatic check: every wall device must sit on the room side of the wall face
            int bad = 0;
            foreach (var (fi, faceY, name) in wallChecks)
            {
                var b = fi.get_BoundingBox(null);
                if (b == null) { _log.WriteLine($"  CHECK {name}: no geometry"); continue; }
                double intoWall = (b.Max.Y - faceY) / MM, out_ = (faceY - b.Min.Y) / MM;
                string st = intoWall > 5 ? "INSIDE WALL" : "ok";
                if (intoWall > 5) bad++;
                _log.WriteLine($"  CHECK {name}: protrudes {out_:0} mm, into wall {Math.Max(0, intoWall):0} mm -> {st}");
            }
            _log.WriteLine($"  WALL CHECK: {wallChecks.Count - bad}/{wallChecks.Count} ok");
            // one close-up 3D image per device (section box around it), front-left view
            try
            {
                var devs = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Where(f => f.Symbol.FamilyName.StartsWith("RFR_T_")).ToList();
                var vft3 = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(f => f.ViewFamily == ViewFamily.ThreeDimensional);
                var shots = new List<(ElementId v, string n)>();
                using (var t = new Transaction(doc, "close-ups"))
                {
                    t.Start();
                    foreach (var fi in devs)
                    {
                        var v = View3D.CreateIsometric(doc, vft3.Id);
                        v.DisplayStyle = DisplayStyle.ShadingWithEdges; v.DetailLevel = ViewDetailLevel.Fine;
                        doc.Regenerate();
                        var b = VisibleSolidBox(fi, v) ?? fi.get_BoundingBox(null); if (b == null) continue;
                        _log.WriteLine($"  visible 3D of {fi.Symbol.FamilyName}: {BbMm(b)} (instance box {BbMm(fi.get_BoundingBox(null))})");
                        v.SetOrientation(new ViewOrientation3D(b.Min - new XYZ(10, 10, -10), new XYZ(1, 1, 2).Normalize(), new XYZ(1, 1, -1).Normalize()));
                        double pad = 60 * MM;
                        v.SetSectionBox(new BoundingBoxXYZ { Min = b.Min - new XYZ(pad, pad, pad), Max = b.Max + new XYZ(pad, pad, pad) });
                        v.SetCategoryHidden(new ElementId(BuiltInCategory.OST_Levels), true);
                        v.SetCategoryHidden(new ElementId(BuiltInCategory.OST_Walls), true);
                        try { v.Name = "CHK_" + fi.Symbol.FamilyName.Replace("RFR_T_", ""); } catch { }
                        shots.Add((v.Id, fi.Symbol.FamilyName.Replace("RFR_T_", "")));
                    }
                    t.Commit();
                }
                foreach (var (vid, n) in shots)
                {
                    var o = new ImageExportOptions { ExportRange = ExportRange.SetOfViews, FilePath = Path.Combine(imgDir, "dev_" + n), HLRandWFViewsFileType = ImageFileType.PNG, ShadowViewsFileType = ImageFileType.PNG, ZoomType = ZoomFitType.FitToPage, PixelSize = 500, FitDirection = FitDirectionType.Horizontal };
                    o.SetViewsAndSheets(new List<ElementId> { vid });
                    doc.ExportImage(o);
                }
                _log.WriteLine($"  close-up images: {shots.Count}");
            }
            catch (Exception ex) { _log.WriteLine("  close-ups FAIL: " + ex.Message); }
            doc.SaveAs(rvtOut, new SaveAsOptions { OverwriteExistingFile = true, MaximumBackups = 1 });
            foreach (var (v, n) in new (View, string)[] { (fp, "1_FloorPlan_Cut3000_1-100"), (rcp, "2_CeilingPlan_1-100"), (v3, "3_View3D") })
            {
                try
                {
                    var o = new ImageExportOptions
                    {
                        ExportRange = ExportRange.SetOfViews, FilePath = Path.Combine(imgDir, n), HLRandWFViewsFileType = ImageFileType.PNG,
                        ShadowViewsFileType = ImageFileType.PNG, ImageResolution = ImageResolution.DPI_300, ZoomType = ZoomFitType.FitToPage, PixelSize = 6000, FitDirection = FitDirectionType.Horizontal
                    };
                    o.SetViewsAndSheets(new List<ElementId> { v.Id });
                    doc.ExportImage(o);
                    _log.WriteLine($"  exported image {n}");
                }
                catch (Exception ex) { _log.WriteLine($"  image {n} FAIL: {ex.Message}"); }
            }
            doc.Close(false);
        }
    }
}
