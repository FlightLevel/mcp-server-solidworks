using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidworksExecution.Models;

namespace SolidworksExecution.Services
{
    // SolidWorksService partial: advanced/mechanical mates, interference detection and component replacement.
    public partial class SolidWorksService
    {
        private static IAssemblyDoc RequireAssembly(IModelDoc2 modelDoc)
        {
            return modelDoc as IAssemblyDoc
                ?? throw new ToolFailed("WRONG_DOCUMENT_TYPE", "This tool needs an ASSEMBLY document to be active.");
        }

        // The n-th default plane (0 Front, 1 Top, 2 Right, then created planes) of a component,
        // or of the assembly itself when comp is null.
        private static IFeature PlaneFeature(IModelDoc2 modelDoc, IComponent2 comp, int index)
        {
            int seen = 0;
            for (var f = (comp != null ? comp.FirstFeature() : modelDoc.FirstFeature()) as IFeature; f != null; f = f.GetNextFeature() as IFeature)
                if (f.GetTypeName2() == "RefPlane" && seen++ == index) return f;
            return null;
        }

        // Faces and edges are IEntity; planes are features, which select differently.
        private static bool SelectMateEntity(IModelDoc2 modelDoc, object entity, int mark)
        {
            var feature = entity as IFeature;
            return feature != null ? feature.Select2(true, mark) : ((IEntity)entity).Select4(true, MarkData(modelDoc, mark));
        }

        public ExecutionResponse AddAdvancedMate(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                var asm = RequireAssembly(modelDoc);
                string type = (p.Value<string>("mate_type") ?? "").ToLowerInvariant();
                var specs = ParseArray(p, "entities");
                double value = p.Value<double?>("value") ?? 0, min = p.Value<double?>("min_value") ?? 0, max = p.Value<double?>("max_value") ?? 0;
                double ratioA = p.Value<double?>("ratio_a") ?? 1, ratioB = p.Value<double?>("ratio_b") ?? 1;
                bool reverse = p.Value<bool?>("reverse") ?? false;
                int align = MateAlignFromName(p.Value<string>("alignment"));
                const double deg = Math.PI / 180.0;

                int needed = type == "width" ? 4 : type == "symmetric" ? 3 : 2;
                if (specs.Count != needed) throw new ToolFailed("MISSING_PARAMETER", $"{type} needs exactly {needed} entities (got {specs.Count}).");
                var ents = new List<object>();
                foreach (var s in specs)
                {
                    string code, msg;
                    object e = GetComponentEntity(asm, s.Value<string>("component") ?? "", (s.Value<string>("kind") ?? "face").ToLowerInvariant(),
                        s.Value<int?>("index") ?? -1, out code, out msg);
                    if (e == null) throw new ToolFailed(code, $"entity {ents.Count}: {msg}");
                    ents.Add(e);
                }

                var before = SnapshotMates(modelDoc, asm);
                // Pre-selection marks: rack 64 / pinion 128, cam 1 / follower 8, everything else 1.
                modelDoc.ClearSelection2(true);
                for (int i = 0; i < ents.Count; i++)
                {
                    int mark = type == "rack_pinion" ? (i == 0 ? 64 : 128) : type == "cam_follower" ? (i == 0 ? 1 : 8) : type == "width" && i > 1 ? 16 : 1;
                    if (!SelectMateEntity(modelDoc, ents[i], mark)) throw new ToolFailed("SELECTION_FAILED", $"entity {i} could not be selected.");
                }
                var sel = modelDoc.SelectionManager as ISelectionMgr;
                object both = new[] { sel.GetSelectedObject6(1, -1), sel.GetSelectedObject6(2, -1) };

                object data;
                switch (type)
                {
                    case "limit_distance":
                        if (max <= min) throw new ToolFailed("INVALID_PARAMETER", "max_value must be greater than min_value (meters).");
                        var dist = (IDistanceMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateDISTANCE);
                        dist.EntitiesToMate = both; dist.MateAlignment = align; dist.FlipDimension = reverse; dist.IsAdvancedMate = true;
                        dist.Distance = Math.Min(max, Math.Max(min, value)); dist.MaximumDistance = max; dist.MinimumDistance = min;
                        data = dist;
                        break;
                    case "limit_angle":
                        if (max <= min) throw new ToolFailed("INVALID_PARAMETER", "max_value must be greater than min_value (degrees).");
                        var ang = (IAngleMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateANGLE);
                        ang.EntitiesToMate = both; ang.MateAlignment = align; ang.FlipDimension = reverse; ang.IsAdvancedMate = true;
                        ang.Angle = Math.Min(max, Math.Max(min, value)) * deg; ang.MaximumAngle = max * deg; ang.MinimumAngle = min * deg;
                        data = ang;
                        break;
                    case "gear":
                        var gear = (IGearMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateGEAR);
                        gear.EntitiesToMate = both; gear.GearRatioNumerator = ratioA; gear.GearRatioDenominator = ratioB; gear.Reverse = reverse;
                        data = gear;
                        break;
                    case "rack_pinion":
                        if (value <= 0) throw new ToolFailed("MISSING_PARAMETER", "value (pinion pitch diameter, meters) is required.");
                        var rack = (IRackPinionMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateRACKPINION);
                        rack.DiameterType = (int)swRackPinionMateDistanceOptions_e.swPinionPitchDiameter; rack.DiameterVal = value; rack.Reverse = reverse;
                        data = rack;
                        break;
                    case "screw":
                        if (value <= 0) throw new ToolFailed("MISSING_PARAMETER", "value (travel per revolution, meters) is required.");
                        var screw = (IScrewMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateSCREW);
                        screw.EntitiesToMate = both; screw.RevolutionType = (int)swScrewMateDistanceOptions_e.swDistancePerRevolution;
                        screw.RevolutionVal = value; screw.Reverse = reverse;
                        data = screw;
                        break;
                    case "slot":
                        var slot = (ISlotMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateSLOT);
                        slot.EntitiesToMate = both; slot.MateAlignment = align;
                        slot.Constraint = (int)swSlotMateConstraintOptions_e.swSlotMateConstraintOption_Free;
                        data = slot;
                        break;
                    case "cam_follower":
                        var cam = (ICamFollowerMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateCAMFOLLOWER);
                        cam.MateAlignment = align;
                        data = cam;
                        break;
                    case "width":
                        if (ents.Any(e => !(e is IFace2))) throw new ToolFailed("INVALID_PARAMETER", "width needs 4 planar faces.");
                        var width = (IWidthMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateWIDTH);
                        width.ConstraintType = (int)swMateWidthOptions_e.swMateWidth_Centered;
                        width.WidthSelection = ents.Take(2).Cast<Face2>().ToArray(); width.TabSelection = ents.Skip(2).Cast<Face2>().ToArray();
                        data = width;
                        break;
                    case "symmetric":
                        var plane = ents[2] as IFeature;
                        if (plane == null) throw new ToolFailed("INVALID_PARAMETER", "The third entity of a symmetric mate must be kind 'plane'.");
                        var sym = (ISymmetricMateFeatureData)asm.CreateMateData((int)swMateType_e.swMateSYMMETRIC);
                        sym.EntitiesToMate = both; sym.SymmetryPlane = plane.GetSpecificFeature2(); sym.MateAlignment = align;
                        data = sym;
                        break;
                    default:
                        throw new ToolFailed("INVALID_PARAMETER",
                            "mate_type must be limit_distance, limit_angle, gear, rack_pinion, screw, slot, cam_follower, width or symmetric.");
                }

                var mate = asm.CreateMate(data) as IFeature;
                modelDoc.ClearSelection2(true);
                if (mate == null)
                    throw new ToolFailed("ADD_MATE_FAILED",
                        $"SolidWorks did not create the {type} mate (swAddMateError_e {((IMateFeatureData)data).ErrorStatus}). Check that the entity kinds fit the mate.");
                modelDoc.EditRebuild3();
                RequireHealthyMate(modelDoc, asm, before, ((IMateFeatureData)data).ErrorStatus);
                return new ToolOutcome { Features = { "mate=" + mate.Name, "type=" + type } };
            });
        }

        public ExecutionResponse CheckInterference(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                var mgr = RequireAssembly(modelDoc).InterferenceDetectionManager;
                try
                {
                    mgr.TreatCoincidenceAsInterference = p.Value<bool?>("include_touching") ?? false;
                    mgr.TreatSubAssembliesAsComponents = false;
                    mgr.IncludeMultibodyPartInterferences = false;
                    mgr.MakeInterferingPartsTransparent = false;
                    var arr = new JArray();
                    foreach (var o in mgr.GetInterferences() as object[] ?? new object[0])
                    {
                        var hit = o as IInterference;
                        if (hit == null) continue;
                        arr.Add(new JObject
                        {
                            ["components"] = new JArray((hit.Components as object[] ?? new object[0]).Select(c => ((IComponent2)c).Name2)),
                            ["volume_mm3"] = Math.Round(hit.Volume * 1e9, 4)
                        });
                    }
                    return new ToolOutcome { Geometry = new JObject { ["count"] = arr.Count, ["interferences"] = arr } };
                }
                finally { mgr.Done(); } // closes the Interference Detection pane
            });
        }

        public ExecutionResponse ReplaceComponent(ToolRequest request)
        {
            return RunTool(request, (p, modelDoc) =>
            {
                var asm = RequireAssembly(modelDoc);
                string file = p.Value<string>("file_path"), name = p.Value<string>("component");
                if (!System.IO.File.Exists(file)) throw new ToolFailed("FILE_NOT_FOUND", $"No file at '{file}'.");
                var comp = FindComponentByName(asm, name);
                if (comp == null) throw new ToolFailed("COMPONENT_NOT_FOUND", $"No top-level component named '{name}'.");
                modelDoc.ClearSelection2(true);
                comp.Select4(false, null, false);
                bool ok = asm.ReplaceComponents2(file, p.Value<string>("config") ?? "", p.Value<bool?>("all_instances") ?? false,
                    (int)swReplaceComponentsConfiguration_e.swReplaceComponentsConfiguration_MatchName, true);
                modelDoc.ClearSelection2(true);
                if (!ok) throw new ToolFailed("REPLACE_FAILED", "SolidWorks did not replace the component. The new file can't have the same file name as the old one.");
                modelDoc.EditRebuild3();
                return new ToolOutcome
                {
                    Features = (asm.GetComponents(true) as object[] ?? new object[0]).Select(c => ((IComponent2)c).Name2).ToList()
                };
            });
        }
    }
}
