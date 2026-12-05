using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidworksExecution.Infrastructure;
using SolidworksExecution.Models;

namespace SolidworksExecution.Services
{
    // SolidWorksService partial: sketch relations/dimensions and model-edge references, i.e. what turns a
    // fixed-coordinate concept sketch into one a human engineer can edit. Also the shared tool envelope.
    // Selection marks and argument meanings come from the SOLIDWORKS 2024 API help for each method.
    public partial class SolidWorksService
    {
        /// <summary>Expected failure inside a tool body; becomes a FAILED response with this code.</summary>
        private sealed class ToolFailed : Exception
        {
            public string Code { get; }
            public ToolFailed(string code, string message) : base(message) { Code = code; }
        }

        private sealed class ToolOutcome
        {
            public List<string> Features = new List<string>();
            public JToken Geometry;
            public string ActiveSketch;
        }

        // The guard preamble + response envelope every tool below shares.
        private ExecutionResponse RunTool(ToolRequest request, Func<JObject, IModelDoc2, ToolOutcome> body)
        {
            if (_guard.IsDuplicate(request.OperationId))
                return _guard.GetDuplicate(request.OperationId);
            int sv = _guard.GetCurrentStateVersion();
            if (!_guard.IsStateVersionValid(request.StateVersion))
                return BuildFailed(request.OperationId, sv, "INVALID_STATE_VERSION",
                    "Incoming state_version does not match current state.");
            if (!EnsureConnected())
                return BuildFailed(request.OperationId, sv, "COM_ATTACH_FAILED",
                    "SolidWorks process not found or COM not registered.");
            try
            {
                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    throw new ToolFailed("NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");

                var outcome = body(request.Params as JObject ?? new JObject(), modelDoc);

                var response = new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = sv + 1,
                    CadState = new CadState
                    {
                        StateVersion = sv + 1,
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = modelDoc is IDrawingDoc ? "DRAWING" : modelDoc is IAssemblyDoc ? "ASSEMBLY" : "PART",
                        ActiveSketch = outcome.ActiveSketch,
                        Features = outcome.Features,
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = outcome.Geometry
                };
                _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (ToolFailed ex) { return BuildFailed(request.OperationId, sv, ex.Code, ex.Message); }
            catch (COMException ex) { return BuildFailed(request.OperationId, sv, "COM_ERROR", ex.Message); }
            catch (Exception ex) { return BuildFailed(request.OperationId, sv, "UNEXPECTED_ERROR", ex.Message); }
        }

        private static JArray ParseArray(JObject p, string name)
        {
            string raw = p.Value<string>(name);
            if (string.IsNullOrWhiteSpace(raw)) return new JArray();
            try { return JArray.Parse(raw); }
            catch (Exception ex) { throw new ToolFailed("INVALID_PARAMETER", $"{name} must be a JSON array: {ex.Message}"); }
        }

        private static IPartDoc RequirePart(IModelDoc2 modelDoc)
        {
            return modelDoc as IPartDoc
                ?? throw new ToolFailed("WRONG_DOCUMENT_TYPE", "This tool needs a PART document to be active.");
        }

        private static void ExitSketch(IModelDoc2 modelDoc)
        {
            if (modelDoc.SketchManager.ActiveSketch != null) modelDoc.SketchManager.InsertSketch(true);
        }

        private static SelectData MarkData(IModelDoc2 modelDoc, int mark)
        {
            var sd = (modelDoc.SelectionManager as ISelectionMgr).CreateSelectData();
            sd.Mark = mark;
            return sd;
        }

        private void SelectFace(IModelDoc2 modelDoc, int index, int mark)
        {
            if (!SelectFaceByIndexAppend(modelDoc, index, mark))
                throw new ToolFailed("FACE_NOT_FOUND",
                    $"Face index {index} could not be selected. Call analyze_model(faces) for valid indices.");
        }

        private void SelectEdge(IModelDoc2 modelDoc, int index, int mark)
        {
            var edges = FlattenEdges(RequirePart(modelDoc));
            if (index < 0 || index >= edges.Count || !((IEntity)edges[index]).Select4(true, MarkData(modelDoc, mark)))
                throw new ToolFailed("EDGE_NOT_FOUND",
                    $"Edge index {index} could not be selected (part has {edges.Count} edges). Call analyze_model(edges) for valid indices.");
        }

        // ------------------------------------------------------------------ sketch references

        private static bool SelectOrigin(IModelDoc2 modelDoc, bool append, int mark)
        {
            if (modelDoc.Extension.SelectByID2("Point1@Origin", "EXTSKETCHPOINT", 0, 0, 0, append, mark, null, 0)) return true;
            // Localized installs name the origin differently.
            foreach (var o in modelDoc.FeatureManager.GetFeatures(true) as object[] ?? new object[0])
            {
                var f = o as IFeature;
                if (f != null && f.GetTypeName2() == "OriginProfileFeature")
                    return modelDoc.Extension.SelectByID2("Point1@" + f.Name, "EXTSKETCHPOINT", 0, 0, 0, append, mark, null, 0);
            }
            return false;
        }

        // Resolve and select a reference inside the ACTIVE sketch, by object. (A coordinate pick takes MODEL
        // coordinates, so it misses on any sketch that isn't on the Front plane.)
        //   s3 = segment 3 · s3.start / s3.end / s3.center = its points · p2 = sketch point 2
        //   e5 = MODEL edge 5 · origin
        // Returns a representative point in sketch coordinates (for placing dimension text), or null.
        private double[] SelectSketchRef(IModelDoc2 modelDoc, ISketch sketch, string reference, bool append)
        {
            string r = (reference ?? "").Trim().ToLowerInvariant();
            var sd = MarkData(modelDoc, 0);
            if (r == "origin")
            {
                if (!SelectOrigin(modelDoc, append, 0)) throw new ToolFailed("ENTITY_NOT_FOUND", "The origin could not be selected.");
                return null;
            }
            string number = r.Length > 1 ? r.Substring(1) : "";
            string part = null;
            int dot = number.IndexOf('.');
            if (dot >= 0) { part = number.Substring(dot + 1); number = number.Substring(0, dot); }
            int idx;
            if (!int.TryParse(number, out idx) || idx < 0 || "sep".IndexOf(r[0]) < 0)
                throw new ToolFailed("INVALID_PARAMETER",
                    $"'{reference}' is not a sketch reference. Use s<i>, s<i>.start, s<i>.end, s<i>.center, p<i>, e<i> (model edge) or origin.");

            if (r[0] == 'e')
            {
                var edges = FlattenEdges(RequirePart(modelDoc));
                if (idx >= edges.Count || !((IEntity)edges[idx]).Select4(append, sd))
                    throw new ToolFailed("ENTITY_NOT_FOUND", $"Model edge {idx} could not be selected (part has {edges.Count} edges).");
                return null;
            }
            if (r[0] == 'p')
            {
                var pts = sketch.GetSketchPoints2() as object[];
                var pt = pts != null && idx < pts.Length ? pts[idx] as ISketchPoint : null;
                if (pt == null || !pt.Select4(append, sd))
                    throw new ToolFailed("ENTITY_NOT_FOUND", $"Sketch point {idx} not found (sketch has {pts?.Length ?? 0}).");
                return new[] { pt.X, pt.Y };
            }
            var segs = sketch.GetSketchSegments() as object[];
            var seg = segs != null && idx < segs.Length ? segs[idx] as ISketchSegment : null;
            if (seg == null)
                throw new ToolFailed("ENTITY_NOT_FOUND",
                    $"Segment '{reference}' not found (sketch has {segs?.Length ?? 0} segments, in analyze_model(sketch) order).");

            ISketchPoint start = null, end = null, center = null;
            int type = seg.GetType();
            if (type == (int)swSketchSegments_e.swSketchLINE)
            {
                start = ((ISketchLine)seg).IGetStartPoint2() as ISketchPoint;
                end = ((ISketchLine)seg).IGetEndPoint2() as ISketchPoint;
            }
            else if (type == (int)swSketchSegments_e.swSketchARC)
            {
                start = ((ISketchArc)seg).IGetStartPoint2() as ISketchPoint;
                end = ((ISketchArc)seg).IGetEndPoint2() as ISketchPoint;
                center = ((ISketchArc)seg).IGetCenterPoint2() as ISketchPoint;
            }

            if (part != null)
            {
                var pt = part == "start" ? start : part == "end" ? end : part == "center" ? center : null;
                if (pt == null || !pt.Select4(append, sd))
                    throw new ToolFailed("ENTITY_NOT_FOUND", $"'{reference}' has no selectable '{part}' point.");
                return new[] { pt.X, pt.Y };
            }
            if (!seg.Select4(append, sd)) throw new ToolFailed("ENTITY_NOT_FOUND", $"Segment '{reference}' could not be selected.");
            if (center != null)
            {
                double rad = ((ISketchArc)seg).GetRadius();
                return new[] { center.X + rad, center.Y + rad };
            }
            return start != null && end != null ? new[] { (start.X + end.X) / 2, (start.Y + end.Y) / 2 } : null;
        }

        private double[] SketchToModel(ISketch sketch, double x, double y)
        {
            var pt = _solidWorks.IGetMathUtility().CreatePoint(new[] { x, y, 0.0 }) as IMathPoint;
            return (double[])((IMathPoint)pt.MultiplyTransform(sketch.ModelToSketchTransform.Inverse())).ArrayData;
        }

        private static string ConstrainedStatus(ISketch sketch)
        {
            switch (sketch.GetConstrainedStatus())
            {
                case (int)swConstrainedStatus_e.swUnderConstrained: return "under_defined";
                case (int)swConstrainedStatus_e.swFullyConstrained: return "fully_defined";
                case (int)swConstrainedStatus_e.swOverConstrained: return "over_defined";
                case (int)swConstrainedStatus_e.swNoSolution: return "no_solution";
                case (int)swConstrainedStatus_e.swInvalidSolution: return "invalid_solution";
                default: return "unknown";
            }
        }

        private static ISketch RequireActiveSketch(IModelDoc2 modelDoc)
        {
            return modelDoc.SketchManager.ActiveSketch as ISketch
                ?? throw new ToolFailed("SKETCH_NOT_ACTIVE", "No active sketch. Call create_sketch or edit_sketch first.");
        }

        // Relation name → SketchAddConstraints ids, tried in order (the 2D ids were renamed in SW 2006).
        private static readonly Dictionary<string, string[]> _relationIds = new Dictionary<string, string[]>
        {
            ["horizontal"] = new[] { "sgHORIZONTAL2D", "sgHORIZONTAL" },
            ["vertical"] = new[] { "sgVERTICAL2D", "sgVERTICAL" },
            ["horizontal_points"] = new[] { "sgHORIZONTALPOINTS2D", "sgHORIZPOINTS" },
            ["vertical_points"] = new[] { "sgVERTICALPOINTS2D", "sgVERTPOINTS" },
            ["coincident"] = new[] { "sgCOINCIDENT" },
            ["merge"] = new[] { "sgMERGEPOINTS" },
            ["concentric"] = new[] { "sgCONCENTRIC" },
            ["coradial"] = new[] { "sgCORADIAL" },
            ["collinear"] = new[] { "sgCOLINEAR" },
            ["parallel"] = new[] { "sgPARALLEL" },
            ["perpendicular"] = new[] { "sgPERPENDICULAR" },
            ["tangent"] = new[] { "sgTANGENT" },
            ["equal"] = new[] { "sgSAMELENGTH" },
            ["midpoint"] = new[] { "sgATMIDDLE" },
            ["symmetric"] = new[] { "sgSYMMETRIC" },
            ["pierce"] = new[] { "sgATPIERCE" },
            ["fix"] = new[] { "sgFIXED" },
        };

        // Dimension creation must never open a dialog (value prompt / "make this dimension driven?").
        private T WithQuietDimensions<T>(Func<T> work)
        {
            var wanted = new Dictionary<int, bool>
            {
                [(int)swUserPreferenceToggle_e.swInputDimValOnCreate] = false,
                [(int)swUserPreferenceToggle_e.swSketchOverdefiningDimsPromptToSetState] = false,
                [(int)swUserPreferenceToggle_e.swSketchOverdefiningDimsSetDrivenByDefault] = true,
            };
            var previous = wanted.Keys.ToDictionary(k => k, k => _solidWorks.GetUserPreferenceToggle(k));
            foreach (var kv in wanted) _solidWorks.SetUserPreferenceToggle(kv.Key, kv.Value);
            try { return work(); }
            finally { foreach (var kv in previous) _solidWorks.SetUserPreferenceToggle(kv.Key, kv.Value); }
        }

        public ExecutionResponse ConstrainSketch(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) => WithQuietDimensions(() =>
            {
                var sketch = RequireActiveSketch(modelDoc);
                var relations = ParseArray(p, "relations");
                var dimensions = ParseArray(p, "dimensions");
                if (relations.Count + dimensions.Count == 0)
                    throw new ToolFailed("MISSING_PARAMETER", "Give at least one relation or dimension.");
                var notes = new JArray();
                int relMade = 0, dimMade = 0;

                foreach (var t in relations)
                {
                    string type = (t.Value<string>("type") ?? "").ToLowerInvariant();
                    try
                    {
                        string[] ids;
                        if (!_relationIds.TryGetValue(type, out ids))
                            throw new ToolFailed("INVALID_PARAMETER", "unknown type. Use one of " + string.Join(", ", _relationIds.Keys));
                        SelectSketchRefs(modelDoc, sketch, t);
                        // SketchAddConstraints returns nothing, so the relation count is the proof it worked.
                        var mgr = sketch.RelationManager;
                        int before = mgr.GetRelationsCount((int)swSketchRelationFilterType_e.swAll);
                        bool added = false;
                        foreach (var id in ids)
                        {
                            modelDoc.SketchAddConstraints(id);
                            added = mgr.GetRelationsCount((int)swSketchRelationFilterType_e.swAll) > before;
                            if (added) break;
                        }
                        if (!added) throw new ToolFailed("RELATION_FAILED", "not added (already present, or not valid for these entities)");
                        relMade++;
                    }
                    catch (ToolFailed ex) { notes.Add($"relation {type} {t["entities"]?.ToString(Newtonsoft.Json.Formatting.None)}: {ex.Message}"); }
                }

                foreach (var t in dimensions)
                {
                    string type = (t.Value<string>("type") ?? "smart").ToLowerInvariant();
                    try
                    {
                        var at = SelectSketchRefs(modelDoc, sketch, t);
                        // Text position decides nothing but legibility, except for angles (which quadrant).
                        var m = SketchToModel(sketch,
                            (at.Count > 0 ? at.Average(a => a[0]) : 0) + (t.Value<double?>("text_dx") ?? 0.008),
                            (at.Count > 0 ? at.Average(a => a[1]) : 0) + (t.Value<double?>("text_dy") ?? 0.008));
                        object made;
                        switch (type)
                        {
                            case "horizontal": made = modelDoc.AddHorizontalDimension2(m[0], m[1], m[2]); break;
                            case "vertical": made = modelDoc.AddVerticalDimension2(m[0], m[1], m[2]); break;
                            case "radius": made = modelDoc.AddRadialDimension2(m[0], m[1], m[2]); break;
                            case "diameter": made = modelDoc.AddDiameterDimension2(m[0], m[1], m[2]); break;
                            case "smart":
                            case "angle": made = modelDoc.AddDimension2(m[0], m[1], m[2]); break;
                            default: throw new ToolFailed("INVALID_PARAMETER", "unknown type. Use smart, horizontal, vertical, radius, diameter or angle");
                        }
                        var dim = (made as IDisplayDimension)?.GetDimension2(0) as IDimension;
                        if (dim == null) throw new ToolFailed("DIMENSION_FAILED", "SolidWorks did not create it");
                        dimMade++;
                        bool driven = dim.DrivenState == (int)swDimensionDrivenState_e.swDimensionDriven;
                        double? value = t.Value<double?>("value");
                        if (value != null && !driven) dim.SystemValue = type == "angle" ? value.Value * Math.PI / 180.0 : value.Value;
                        string name = t.Value<string>("name");
                        if (!string.IsNullOrEmpty(name)) dim.Name = name;
                        notes.Add(driven
                            ? $"dimension {dim.FullName}: reference only, because the sketch was already defined there"
                            : $"dimension {dim.FullName} = {R6(dim.SystemValue)}");
                    }
                    catch (ToolFailed ex) { notes.Add($"dimension {type} {t["entities"]?.ToString(Newtonsoft.Json.Formatting.None)}: {ex.Message}"); }
                }
                modelDoc.ClearSelection2(true);
                modelDoc.GraphicsRedraw2();
                if (relMade + dimMade == 0)
                    throw new ToolFailed("NOTHING_ADDED", string.Join(" | ", notes.Select(x => x.ToString())));
                return new ToolOutcome
                {
                    ActiveSketch = (sketch as IFeature)?.Name,
                    Geometry = new JObject
                    {
                        ["relations_added"] = relMade,
                        ["dimensions_added"] = dimMade,
                        ["sketch_status"] = ConstrainedStatus(sketch),
                        ["notes"] = notes
                    }
                };
            }));
        }

        private List<double[]> SelectSketchRefs(IModelDoc2 modelDoc, ISketch sketch, JToken record)
        {
            var refs = record["entities"] as JArray;
            if (refs == null || refs.Count == 0) throw new ToolFailed("MISSING_PARAMETER", "entities is required");
            modelDoc.ClearSelection2(true);
            var at = new List<double[]>();
            for (int i = 0; i < refs.Count; i++)
            {
                var pos = SelectSketchRef(modelDoc, sketch, refs[i].ToString(), i > 0);
                if (pos != null) at.Add(pos);
            }
            return at;
        }

        private static double SolidVolume(IModelDoc2 modelDoc)
        {
            double v = 0;
            foreach (var b in (modelDoc as IPartDoc)?.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[] ?? new object[0])
            {
                var mp = (b as IBody2)?.GetMassProperties(1.0) as double[];
                if (mp != null && mp.Length > 3) v += mp[3];
            }
            return v;
        }

        // GetFeatures(false) also lists sketches absorbed into extrudes, cuts and holes.
        private static List<IFeature> SketchFeatures(IModelDoc2 modelDoc)
        {
            return (modelDoc.FeatureManager.GetFeatures(false) as object[] ?? new object[0])
                .OfType<IFeature>().Where(f => f.GetTypeName2() == "ProfileFeature").ToList();
        }

        public ExecutionResponse FullyDefineSketches(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) => WithQuietDimensions(() =>
            {
                RequirePart(modelDoc);
                ExitSketch(modelDoc);
                var names = ParseArray(p, "sketches").Select(t => t.ToString()).ToList();
                if (names.Count == 0) names = SketchFeatures(modelDoc).Select(f => f.Name).Distinct().ToList();
                if (names.Count == 0) throw new ToolFailed("SKETCH_NOT_FOUND", "The part has no 2D sketches.");

                int mask = (int)(swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Horizontal
                    | swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Vertical
                    | swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Tangent
                    | swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Perpendicular
                    | swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Colinear
                    | swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Concentric
                    | swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Parallel
                    | swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Coincident);
                // Equal and Midpoint are opt-in: they can tie together features that only happen to match.
                if (p.Value<bool?>("infer_equal") ?? false)
                    mask |= (int)(swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Equal
                        | swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Midpoint);

                double volumeBefore = SolidVolume(modelDoc);
                var report = new JObject();
                int done = 0;
                foreach (var name in names)
                {
                    // Looked up again each time: leaving a sketch rebuilds the part and can stale the old object.
                    var feat = SketchFeatures(modelDoc).FirstOrDefault(f => f.Name == name);
                    var sk = feat?.GetSpecificFeature2() as ISketch;
                    if (sk == null) { report[name] = "not found"; continue; }
                    if (sk.Is3D()) { report[name] = "skipped (3D sketch)"; continue; }
                    if (sk.GetConstrainedStatus() == (int)swConstrainedStatus_e.swFullyConstrained)
                    { report[name] = "already fully_defined"; done++; continue; }
                    modelDoc.ClearSelection2(true);
                    if (!feat.Select2(false, 0)) { report[name] = "could not be selected"; continue; }
                    modelDoc.EditSketch();
                    var active = modelDoc.SketchManager.ActiveSketch as ISketch;
                    if (active == null) { report[name] = "could not be opened for editing"; continue; }
                    try
                    {
                        // Mark 6 = horizontal (2) | vertical (4) datum: dimension everything from the origin.
                        if (!SelectOrigin(modelDoc, false, 6)) { report[name] = "origin could not be selected"; continue; }
                        modelDoc.SketchManager.FullyDefineSketch(true, true, mask, true, 1, null, 1, null, 1, 1);
                        string status = ConstrainedStatus(active);
                        report[name] = status;
                        if (status == "fully_defined") done++;
                    }
                    finally { ExitSketch(modelDoc); }
                }
                modelDoc.ClearSelection2(true);
                modelDoc.EditRebuild3();
                double volumeAfter = SolidVolume(modelDoc);
                var geo = new JObject { ["fully_defined"] = done, ["total"] = names.Count, ["sketches"] = report };
                if (Math.Abs(volumeAfter - volumeBefore) > 1e-6 * Math.Max(volumeBefore, 1e-12))
                    geo["warning"] = $"Solid volume changed from {volumeBefore:G6} to {volumeAfter:G6} m^3. Check the model, and undo if this is wrong.";
                return new ToolOutcome { Geometry = geo };
            }));
        }

        public ExecutionResponse ReferenceModelEdges(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                var sketch = RequireActiveSketch(modelDoc);
                string mode = (p.Value<string>("mode") ?? "convert").ToLowerInvariant();
                var edges = ParseArray(p, "edge_indices");
                int face = p.Value<int?>("face_index") ?? -1;
                if (edges.Count == 0 && face < 0) throw new ToolFailed("MISSING_PARAMETER", "Give edge_indices or face_index.");
                int before = (sketch.GetSketchSegments() as object[])?.Length ?? 0;
                modelDoc.ClearSelection2(true);
                if (face >= 0) SelectFace(modelDoc, face, 0);
                foreach (var e in edges) SelectEdge(modelDoc, e.Value<int>(), 0);
                bool ok;
                if (mode == "convert")
                    ok = modelDoc.SketchManager.SketchUseEdge3(false, p.Value<bool?>("inner_loops") ?? false);
                else if (mode == "offset")
                {
                    double d = p.Value<double?>("offset") ?? 0;
                    if (d == 0) throw new ToolFailed("MISSING_PARAMETER", "offset (meters, negative flips the side) is required for mode 'offset'.");
                    ok = modelDoc.SketchManager.SketchOffset2(d, false, false,
                        (int)swSkOffsetCapEndType_e.swSkOffsetNoCaps,
                        (int)swSkOffsetMakeConstructionType_e.swSkOffsetDontMakeConstruction, true);
                }
                else throw new ToolFailed("INVALID_PARAMETER", "mode must be 'convert' or 'offset'.");
                modelDoc.ClearSelection2(true);
                int total = (sketch.GetSketchSegments() as object[])?.Length ?? 0;
                if (!ok || total <= before)
                    throw new ToolFailed("REFERENCE_FAILED",
                        "SolidWorks created no sketch geometry from that selection. The edges must project onto the sketch plane as curves.");
                return new ToolOutcome
                {
                    ActiveSketch = (sketch as IFeature)?.Name,
                    Geometry = new JObject
                    {
                        ["segments_added"] = total - before,
                        ["segment_count"] = total,
                        ["sketch_status"] = ConstrainedStatus(sketch)
                    }
                };
            });
        }
    }
}
