using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidworksExecution.Infrastructure;
using SolidworksExecution.Models;

namespace SolidworksExecution.Services
{
    // SolidWorksService partial: Hole Wizard, cosmetic threads, shell/draft/dome, extra reference planes,
    // equations, configurations, undo and view capture. Envelope and selection helpers: Handoff.cs.
    public partial class SolidWorksService
    {
        private static int TopFeatureCount(IModelDoc2 modelDoc)
        {
            return (modelDoc.FeatureManager.GetFeatures(true) as object[])?.Length ?? 0;
        }

        // Runs a feature API that returns nothing; the proof it worked is a new feature in the tree.
        private static string NewFeature(IModelDoc2 modelDoc, string what, Action create)
        {
            int before = TopFeatureCount(modelDoc);
            create();
            if (TopFeatureCount(modelDoc) <= before)
                throw new ToolFailed("FEATURE_FAILED", $"SolidWorks did not create the {what}. Check the selected faces and the size.");
            return LastFeatureName(modelDoc);
        }

        // ------------------------------------------------------------------ Hole Wizard / threads

        public ExecutionResponse HoleWizard(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                var faces = FlattenFaces(RequirePart(modelDoc));
                ExitSketch(modelDoc);
                string holeType = (p.Value<string>("hole_type") ?? "").ToLowerInvariant();
                string standard = (p.Value<string>("standard") ?? "ansi_metric").ToLowerInvariant();
                string size = p.Value<string>("size");
                int faceIndex = p.Value<int?>("face_index") ?? -1;
                double depth = p.Value<double?>("depth") ?? 0;
                double threadDepth = p.Value<double?>("thread_depth") ?? 0;
                var positions = ParseArray(p, "positions");
                if (string.IsNullOrEmpty(size))
                    throw new ToolFailed("MISSING_PARAMETER", "size is required, exactly as the Hole Wizard lists it (e.g. M6, M6x1.0, 1/4, 1/4-20).");
                if (positions.Count == 0)
                    throw new ToolFailed("MISSING_PARAMETER", "positions is required: [[x,y,z], ...] model coordinates in meters, on the face.");
                if (faceIndex < 0 || faceIndex >= faces.Count)
                    throw new ToolFailed("FACE_NOT_FOUND", $"face_index {faceIndex} is out of range (part has {faces.Count} faces).");
                var face = faces[faceIndex];
                if (!((ISurface)face.GetSurface()).IsPlane())
                    throw new ToolFailed("INVALID_PARAMETER", "Hole Wizard holes need a planar face.");

                // Fastener types in the order: clearance, drill, tapped, counterbore, countersink.
                swWzdHoleStandards_e std;
                swWzdHoleStandardFastenerTypes_e[] fastener;
                switch (standard)
                {
                    case "ansi_inch":
                        std = swWzdHoleStandards_e.swStandardAnsiInch;
                        fastener = new[]
                        {
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiInchScrewClearances,
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiInchAllDrillSizes,
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiInchTappedHole,
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiInchSocketCapScrew,
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiInchFlatSocket82
                        };
                        break;
                    case "ansi_metric":
                        std = swWzdHoleStandards_e.swStandardAnsiMetric;
                        fastener = new[]
                        {
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiMetricScrewClearances,
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiMetricDrillSizes,
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiMetricTappedHole,
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiMetricSocketHeadCapScrew,
                            swWzdHoleStandardFastenerTypes_e.swStandardAnsiMetricFlatSocket82
                        };
                        break;
                    case "iso":
                        std = swWzdHoleStandards_e.swStandardISO;
                        fastener = new[]
                        {
                            swWzdHoleStandardFastenerTypes_e.swStandardISOScrewClearances,
                            swWzdHoleStandardFastenerTypes_e.swStandardISODrillSizes,
                            swWzdHoleStandardFastenerTypes_e.swStandardISOTappedHole,
                            swWzdHoleStandardFastenerTypes_e.swStandardISOSocketHeadCap,
                            swWzdHoleStandardFastenerTypes_e.swStandardISOSocketCTSKFlatHead
                        };
                        break;
                    default: throw new ToolFailed("INVALID_PARAMETER", "standard must be ansi_inch, ansi_metric or iso.");
                }

                // -1 means "take it from the standard". v = Value1..Value12, whose meaning depends on the type.
                var v = Enumerable.Repeat(-1.0, 12).ToArray();
                swWzdGeneralHoleTypes_e generic;
                int kind;
                string threadClass = "";
                switch (holeType)
                {
                    case "clearance":
                        generic = swWzdGeneralHoleTypes_e.swWzdHole; kind = 0;
                        v[0] = (int)swWzdHoleScrewClearanceTypes_e.swScrewClearanceNormal;
                        break;
                    case "drill":
                        generic = swWzdGeneralHoleTypes_e.swWzdHole; kind = 1;
                        break;
                    case "tapped":
                        generic = swWzdGeneralHoleTypes_e.swWzdTap; kind = 2;
                        if (threadDepth > 0) v[0] = threadDepth;
                        v[6] = (int)swWzdHoleCosmeticThreadTypes_e.swCosmeticThreadWithCallout;
                        v[7] = (int)(depth > 0 || threadDepth > 0
                            ? swWzdHoleThreadEndCondition_e.swEndThreadTypeBLIND
                            : swWzdHoleThreadEndCondition_e.swEndThreadTypeTHROUGH_ALL);
                        if (standard == "ansi_inch") threadClass = "2B";
                        break;
                    case "counterbore":
                        generic = swWzdGeneralHoleTypes_e.swWzdCounterBore; kind = 3;
                        v[3] = (int)swWzdHoleScrewClearanceTypes_e.swScrewClearanceNormal;
                        break;
                    case "countersink":
                        generic = swWzdGeneralHoleTypes_e.swWzdCounterSink; kind = 4;
                        v[3] = (int)swWzdHoleScrewClearanceTypes_e.swScrewClearanceNormal;
                        break;
                    default: throw new ToolFailed("INVALID_PARAMETER", "hole_type must be clearance, drill, tapped, counterbore or countersink.");
                }

                var points = new List<double[]>();
                foreach (var t in positions)
                {
                    var q = Point3(t);
                    var near = face.GetClosestPointOn(q[0], q[1], q[2]) as double[];
                    if (near == null || Distance(near, q) > 1e-5)
                        throw new ToolFailed("INVALID_PARAMETER", $"Position ({q[0]}, {q[1]}, {q[2]}) is not on face {faceIndex}.");
                    points.Add(q);
                }

                modelDoc.ClearSelection2(true);
                var sd = MarkData(modelDoc, 0);
                sd.X = points[0][0]; sd.Y = points[0][1]; sd.Z = points[0][2]; // the pick point places the first hole
                if (!((IEntity)face).Select4(false, sd))
                    throw new ToolFailed("FACE_NOT_FOUND", $"Face {faceIndex} could not be selected.");

                bool through = depth <= 0;
                var feature = modelDoc.FeatureManager.HoleWizard5((int)generic, (int)std, (int)fastener[kind], size,
                    (short)(through ? swEndConditions_e.swEndCondThroughAll : swEndConditions_e.swEndCondBlind),
                    -1, through ? -1 : depth, -1,
                    v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9], v[10], v[11],
                    threadClass, false, true, true, false, false, false) as IFeature;
                if (feature == null)
                    throw new ToolFailed("HOLE_WIZARD_FAILED",
                        $"SolidWorks rejected size '{size}' for a {standard} {holeType} hole. The size must match the Hole Wizard's own list exactly.");
                string name = feature.Name;
                try { PlaceHoles(modelDoc, feature, points); }
                catch (ToolFailed ex)
                {
                    throw new ToolFailed(ex.Code, $"{name} was created, but its holes are not all in position: {ex.Message} Delete it or position it by hand.");
                }
                return new ToolOutcome { Features = { name }, Geometry = BuildBodySummary(modelDoc) };
            });
        }

        // The Hole Wizard keeps its locations as points in a position sketch under the feature (the other
        // sub-sketch is the hole profile, which has segments). One point = one hole.
        private void PlaceHoles(IModelDoc2 modelDoc, IFeature hole, List<double[]> points)
        {
            IFeature position = null;
            for (var sub = hole.GetFirstSubFeature() as IFeature; sub != null; sub = sub.GetNextSubFeature() as IFeature)
            {
                var s = sub.GetSpecificFeature2() as ISketch;
                if (s != null && ((s.GetSketchSegments() as object[])?.Length ?? 0) == 0) { position = sub; break; }
            }
            if (position == null) throw new ToolFailed("POSITION_SKETCH_NOT_FOUND", "the position sketch was not found.");
            modelDoc.ClearSelection2(true);
            position.Select2(false, 0);
            modelDoc.EditSketch();
            var sketch = modelDoc.SketchManager.ActiveSketch as ISketch;
            if (sketch == null) throw new ToolFailed("SKETCH_EDIT_FAILED", "the position sketch could not be opened.");
            bool addToDb = modelDoc.SketchManager.AddToDB;
            modelDoc.SketchManager.AddToDB = true; // no snapping to nearby geometry
            try
            {
                var math = _solidWorks.IGetMathUtility();
                for (int i = 0; i < points.Count; i++)
                {
                    double[] c = points[i];
                    if (!sketch.Is3D())
                        c = (double[])((IMathPoint)((IMathPoint)math.CreatePoint(c)).MultiplyTransform(sketch.ModelToSketchTransform)).ArrayData;
                    var first = i == 0 ? (sketch.GetSketchPoints2() as object[])?.FirstOrDefault() as ISketchPoint : null;
                    if (first != null)
                    {
                        first.SetCoords(c[0], c[1], c[2]);
                        if (Distance(new[] { first.X, first.Y, first.Z }, c) > 1e-6)
                            throw new ToolFailed("POSITION_FAILED", "the first hole did not move to its position.");
                    }
                    else if (modelDoc.SketchManager.CreatePoint(c[0], c[1], c[2]) == null)
                        throw new ToolFailed("POSITION_FAILED", $"hole {i + 1} could not be placed.");
                }
            }
            finally
            {
                modelDoc.SketchManager.AddToDB = addToDb;
                ExitSketch(modelDoc);
                modelDoc.EditRebuild3();
            }
        }

        private static double[] Point3(JToken t)
        {
            var a = t as JArray;
            if (a == null || a.Count != 3) throw new ToolFailed("INVALID_PARAMETER", "Each point must be [x, y, z] in meters.");
            return a.Select(n => n.Value<double>()).ToArray();
        }

        private static double Distance(double[] a, double[] b)
        {
            return Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2) + Math.Pow(a[2] - b[2], 2));
        }

        public ExecutionResponse AddCosmeticThread(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                ExitSketch(modelDoc);
                double diameter = p.Value<double?>("diameter") ?? 0, depth = p.Value<double?>("depth") ?? 0;
                if (diameter <= 0) throw new ToolFailed("MISSING_PARAMETER", "diameter (meters) is required.");
                modelDoc.ClearSelection2(true);
                SelectEdge(modelDoc, p.Value<int?>("edge_index") ?? -1, 0);
                var f = modelDoc.FeatureManager.InsertCosmeticThread3(
                    (int)swCosmeticStandardType_e.swStandardType_StandardNone, "", "", diameter,
                    (int)(depth > 0 ? swCosmeticEndConditions_e.swEndConditionBlind : swCosmeticEndConditions_e.swEndConditionThrough),
                    depth, p.Value<string>("callout") ?? "") as IFeature;
                modelDoc.ClearSelection2(true);
                if (f == null)
                    throw new ToolFailed("THREAD_FAILED",
                        "SolidWorks did not create the thread. The edge must be the circular end of a cylinder; diameter is the minor diameter on a shaft and the major diameter in a hole.");
                return new ToolOutcome { Features = { f.Name } };
            });
        }

        // ------------------------------------------------------------------ shell / draft / dome

        public ExecutionResponse AddFaceFeature(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                RequirePart(modelDoc);
                ExitSketch(modelDoc);
                string type = (p.Value<string>("feature_type") ?? "").ToLowerInvariant();
                var faces = ParseArray(p, "face_indices").Select(t => t.Value<int>()).ToList();
                double value = p.Value<double?>("value") ?? 0;
                bool reverse = p.Value<bool?>("reverse") ?? false;
                if (value <= 0)
                    throw new ToolFailed("MISSING_PARAMETER", "value must be > 0 (shell thickness or dome height in meters, draft angle in degrees).");
                if (faces.Count == 0 && type != "shell") throw new ToolFailed("MISSING_PARAMETER", "face_indices is required.");
                modelDoc.ClearSelection2(true);
                string name;
                switch (type)
                {
                    case "shell":
                        foreach (int f in faces) SelectFace(modelDoc, f, 1);
                        name = NewFeature(modelDoc, type, () => modelDoc.InsertFeatureShell(value, reverse));
                        break;
                    case "dome":
                        foreach (int f in faces) SelectFace(modelDoc, f, 1);
                        name = NewFeature(modelDoc, type, () => modelDoc.InsertDome(value, reverse, false));
                        break;
                    case "draft":
                        string plane = p.Value<string>("neutral_plane");
                        if (string.IsNullOrEmpty(plane)) SelectFace(modelDoc, p.Value<int?>("neutral_face_index") ?? -1, 1);
                        else if (!SelectPlaneFlexible(modelDoc, plane, true, 1)) throw new ToolFailed("PLANE_NOT_FOUND", $"Plane '{plane}' not found.");
                        foreach (int f in faces) SelectFace(modelDoc, f, 2);
                        name = (modelDoc.FeatureManager.InsertMultiFaceDraft(value * Math.PI / 180.0, reverse, false, 0, false, false) as IFeature)?.Name
                            ?? throw new ToolFailed("FEATURE_FAILED", "SolidWorks did not create the draft. Check the neutral plane and the faces.");
                        break;
                    default: throw new ToolFailed("INVALID_PARAMETER", "feature_type must be shell, draft or dome.");
                }
                modelDoc.ClearSelection2(true);
                return new ToolOutcome { Features = { name }, Geometry = BuildBodySummary(modelDoc) };
            });
        }

        // ------------------------------------------------------------------ angled / 3-point / mid planes, cylinder axis

        public ExecutionResponse AddReferencePlane(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                RequirePart(modelDoc);
                ExitSketch(modelDoc);
                var faces = ParseArray(p, "face_indices").Select(t => t.Value<int>()).ToList();
                const int coincident = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Coincident;
                const int mid = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_MidPlane;
                IFeature made;
                modelDoc.ClearSelection2(true);
                switch ((p.Value<string>("type") ?? "").ToLowerInvariant())
                {
                    case "angled":
                        string plane = p.Value<string>("plane"), axis = p.Value<string>("axis_name");
                        if (string.IsNullOrEmpty(plane)) SelectFace(modelDoc, faces.Count > 0 ? faces[0] : -1, 0);
                        else if (!SelectPlaneFlexible(modelDoc, plane, true, 0)) throw new ToolFailed("PLANE_NOT_FOUND", $"Plane '{plane}' not found.");
                        if (string.IsNullOrEmpty(axis)) SelectEdge(modelDoc, p.Value<int?>("edge_index") ?? -1, 1);
                        else if (!modelDoc.Extension.SelectByID2(axis, "AXIS", 0, 0, 0, true, 1, null, 0)) throw new ToolFailed("AXIS_NOT_FOUND", $"Axis '{axis}' not found.");
                        double angle = p.Value<double?>("angle") ?? 0;
                        int constraint = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Angle;
                        if (angle < 0) constraint |= (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip;
                        made = modelDoc.FeatureManager.InsertRefPlane(constraint, Math.Abs(angle) * Math.PI / 180.0, coincident, 0, 0, 0) as IFeature;
                        break;
                    case "three_points":
                        var pts = ParseArray(p, "points");
                        if (pts.Count != 3) throw new ToolFailed("MISSING_PARAMETER", "points must hold exactly 3 [x,y,z] vertex positions.");
                        for (int i = 0; i < 3; i++) SelectVertexAt(modelDoc, Point3(pts[i]), i);
                        made = modelDoc.FeatureManager.InsertRefPlane(coincident, 0, coincident, 0, coincident, 0) as IFeature;
                        break;
                    case "midplane":
                        if (faces.Count != 2) throw new ToolFailed("MISSING_PARAMETER", "face_indices must hold exactly 2 faces.");
                        SelectFace(modelDoc, faces[0], 0);
                        SelectFace(modelDoc, faces[1], 1);
                        made = modelDoc.FeatureManager.InsertRefPlane(mid, 0, mid, 0, 0, 0) as IFeature;
                        break;
                    case "cylinder_axis":
                        SelectFace(modelDoc, faces.Count > 0 ? faces[0] : -1, 0);
                        return new ToolOutcome { Features = { NewFeature(modelDoc, "axis", () => modelDoc.InsertAxis2(true)) } };
                    default: throw new ToolFailed("INVALID_PARAMETER", "type must be angled, three_points, midplane or cylinder_axis.");
                }
                modelDoc.ClearSelection2(true);
                if (made == null) throw new ToolFailed("REFERENCE_GEOMETRY_FAILED", "SolidWorks did not create the plane from those references.");
                return new ToolOutcome { Features = { made.Name } };
            });
        }

        private void SelectVertexAt(IModelDoc2 modelDoc, double[] q, int mark)
        {
            foreach (var e in FlattenEdges(RequirePart(modelDoc)))
                foreach (var o in new[] { e.GetStartVertex(), e.GetEndVertex() })
                {
                    var c = (o as IVertex)?.GetPoint() as double[];
                    if (c != null && Distance(c, q) < 1e-5 && ((IEntity)o).Select4(true, MarkData(modelDoc, mark))) return;
                }
            throw new ToolFailed("VERTEX_NOT_FOUND", $"No model vertex at ({q[0]}, {q[1]}, {q[2]}).");
        }

        // ------------------------------------------------------------------ equations / configurations / undo / view

        public ExecutionResponse ManageEquations(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                var mgr = modelDoc.GetEquationMgr();
                string action = (p.Value<string>("action") ?? "list").ToLowerInvariant();
                string name = (p.Value<string>("name") ?? "").Trim().Trim('"');
                string lhs = "\"" + name + "\"";
                int at = -1;
                for (int i = 0; i < mgr.GetCount(); i++)
                    if (string.Equals((mgr.Equation[i] ?? "").Split('=')[0].Trim(), lhs, StringComparison.OrdinalIgnoreCase)) at = i;
                if (action != "list" && name == "") throw new ToolFailed("MISSING_PARAMETER", "name is required.");
                if (action == "set")
                {
                    string expr = p.Value<string>("expression");
                    if (string.IsNullOrWhiteSpace(expr)) throw new ToolFailed("MISSING_PARAMETER", "expression is required.");
                    string eq = lhs + " = " + expr;
                    if (at >= 0) mgr.Equation[at] = eq;
                    else if (mgr.Add2(-1, eq, true) < 0) throw new ToolFailed("EQUATION_FAILED", $"SolidWorks rejected: {eq}");
                    mgr.EvaluateAll();
                    modelDoc.EditRebuild3();
                }
                else if (action == "delete")
                {
                    if (at < 0) throw new ToolFailed("EQUATION_NOT_FOUND", $"No equation for {lhs}.");
                    mgr.Delete(at);
                    modelDoc.EditRebuild3();
                }
                else if (action != "list") throw new ToolFailed("INVALID_PARAMETER", "action must be list, set or delete.");
                var arr = new JArray();
                for (int i = 0; i < mgr.GetCount(); i++)
                    arr.Add(new JObject { ["equation"] = mgr.Equation[i], ["value"] = mgr.Value[i], ["global_variable"] = mgr.GlobalVariable[i] });
                return new ToolOutcome { Geometry = new JObject { ["equations"] = arr } };
            });
        }

        public ExecutionResponse ManageConfigurations(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                string action = (p.Value<string>("action") ?? "list").ToLowerInvariant();
                string name = p.Value<string>("name") ?? "";
                if (action != "list" && name == "") throw new ToolFailed("MISSING_PARAMETER", "name is required.");
                switch (action)
                {
                    case "list": break;
                    case "add":
                        if (modelDoc.ConfigurationManager.AddConfiguration2(name, "", "", 0, "", p.Value<string>("description") ?? "", true) == null)
                            throw new ToolFailed("CONFIGURATION_FAILED", $"Could not add '{name}'. It may already exist.");
                        break;
                    case "activate":
                        if (!modelDoc.ShowConfiguration2(name)) throw new ToolFailed("CONFIGURATION_FAILED", $"Could not activate '{name}'.");
                        break;
                    case "delete":
                        if (!modelDoc.DeleteConfiguration2(name))
                            throw new ToolFailed("CONFIGURATION_FAILED", $"Could not delete '{name}'. The active configuration can't be deleted.");
                        break;
                    default: throw new ToolFailed("INVALID_PARAMETER", "action must be list, add, activate or delete.");
                }
                return new ToolOutcome
                {
                    Geometry = new JObject
                    {
                        ["active"] = modelDoc.ConfigurationManager.ActiveConfiguration?.Name,
                        ["configurations"] = new JArray(modelDoc.GetConfigurationNames() as string[] ?? new string[0])
                    }
                };
            });
        }

        public ExecutionResponse Undo(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                int before = TopFeatureCount(modelDoc);
                modelDoc.EditUndo2(Math.Max(1, p.Value<int?>("steps") ?? 1));
                return new ToolOutcome
                {
                    ActiveSketch = (modelDoc.SketchManager.ActiveSketch as IFeature)?.Name,
                    Features = { LastFeatureName(modelDoc) },
                    Geometry = new JObject { ["features_before"] = before, ["features_after"] = TopFeatureCount(modelDoc) }
                };
            });
        }

        public ExecutionResponse CaptureView(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                // swStandardViews_e
                int id = Array.IndexOf(new[] { "", "front", "back", "left", "right", "top", "bottom", "isometric" },
                    (p.Value<string>("view") ?? "").ToLowerInvariant());
                if (id > 0 && !(modelDoc is IDrawingDoc))
                {
                    modelDoc.ShowNamedView2("", id);
                    modelDoc.ViewZoomtofit2();
                }
                string bmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "solidpilot-" + Guid.NewGuid().ToString("N") + ".bmp");
                try
                {
                    if (!modelDoc.SaveBMP(bmp, 1280, 800) || !System.IO.File.Exists(bmp))
                        throw new ToolFailed("CAPTURE_FAILED", "SolidWorks could not save the view.");
                    using (var img = System.Drawing.Image.FromFile(bmp))
                        return new ToolOutcome { Geometry = new JObject { ["png_base64"] = SolidWorksWindows.ToPngBase64(img) } };
                }
                finally { try { System.IO.File.Delete(bmp); } catch { } }
            });
        }
    }
}
