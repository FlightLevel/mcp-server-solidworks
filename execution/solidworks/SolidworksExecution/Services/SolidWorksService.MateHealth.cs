using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksExecution.Services
{
    // SolidWorksService partial: mate health. SolidWorks keeps a failed mate in the tree and flags it
    // there, so the state of a mate comes from IFeature.GetErrorCode2, never from the add call alone.
    public partial class SolidWorksService
    {
        /// <summary>Everything needed to tell what a new mate changed, and to confirm it was undone.</summary>
        private sealed class MateSnapshot
        {
            public HashSet<string> Names;
            public Dictionary<string, JObject> Problems;
            public Dictionary<string, double[]> Transforms;
        }

        private static List<IFeature> MateFeatures(IModelDoc2 modelDoc)
        {
            var list = new List<IFeature>();
            for (var f = modelDoc.FirstFeature() as IFeature; f != null; f = f.GetNextFeature() as IFeature)
            {
                if (f.GetTypeName2() != "MateGroup") continue;
                for (var m = f.GetFirstSubFeature() as IFeature; m != null; m = m.GetNextSubFeature() as IFeature)
                    if (m.GetSpecificFeature2() is IMate2) list.Add(m);
            }
            return list;
        }

        // Adds health to a mate's JSON only when there is something to say (large assemblies); returns true
        // when the mate is in error.
        //   broken       - a side lost the face/edge it was mated to; lost_reference names the component
        //   over_defined - both sides are intact but the mate conflicts with others
        //   error        - any other SolidWorks error code
        // The code alone cannot separate the first two: SolidWorks 2024 returned 51 for both a deleted face
        // and a conflict (measured 2026-12-17), not the documented MateOverdefined / MateBroken values.
        private static bool AppendMateHealth(JObject mj, IFeature feat)
        {
            if (feat.IsSuppressed()) { mj["health"] = "suppressed"; return false; }
            bool warning;
            int code = feat.GetErrorCode2(out warning);
            if (code == (int)swFeatureError_e.swFeatureErrorNone) return false;

            var mate = (IMate2)feat.GetSpecificFeature2();
            var lost = new JArray();
            for (int i = 0; i < mate.GetMateEntityCount(); i++)
            {
                var side = mate.MateEntity(i);
                if (side != null && side.Reference == null) lost.Add(side.ReferenceComponent?.Name2);
            }
            const int observedMateError = 51;
            mj["health"] = lost.Count > 0 ? "broken"
                : code == observedMateError || code == (int)swFeatureError_e.swFeatureErrorMateOverdefined ? "over_defined"
                : "error";
            if (lost.Count > 0) mj["lost_reference"] = lost;
            mj["error_code"] = code;
            if (warning) mj["warning"] = true;
            return true;
        }

        private static Dictionary<string, JObject> MateProblems(IEnumerable<IFeature> mates)
        {
            var problems = new Dictionary<string, JObject>();
            foreach (var feat in mates)
            {
                var mj = new JObject { ["name"] = feat.Name };
                if (!AppendMateHealth(mj, feat)) continue;
                var mate = (IMate2)feat.GetSpecificFeature2();
                mj["type"] = MateTypeName(mate.Type);
                var comps = new JArray();
                for (int i = 0; i < mate.GetMateEntityCount(); i++)
                    comps.Add(mate.MateEntity(i)?.ReferenceComponent?.Name2);
                mj["components"] = comps;
                problems[feat.Name] = mj;
            }
            return problems;
        }

        private static bool NeedsRebuild(IModelDoc2 modelDoc)
        {
            return modelDoc.Extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt;
        }

        private static JObject ReadMateHealth(IModelDoc2 modelDoc)
        {
            var mates = MateFeatures(modelDoc);
            var problems = MateProblems(mates);
            int suppressed = mates.Count(m => m.IsSuppressed());
            return new JObject
            {
                ["mate_count"] = mates.Count,
                ["ok"] = mates.Count - suppressed - problems.Count,
                ["suppressed"] = suppressed,
                ["problem_count"] = problems.Count,
                ["problems"] = new JArray(problems.Values),
                ["needs_rebuild"] = NeedsRebuild(modelDoc)
            };
        }

        private MateSnapshot SnapshotMates(IModelDoc2 modelDoc, IAssemblyDoc asm)
        {
            // Pending part edits can break mates on the next rebuild; settle them first so the new
            // mate is not blamed for them.
            if (NeedsRebuild(modelDoc)) modelDoc.EditRebuild3();
            var mates = MateFeatures(modelDoc);
            return new MateSnapshot
            {
                Names = new HashSet<string>(mates.Select(m => m.Name)),
                Problems = MateProblems(mates),
                Transforms = TopLevelTransforms(asm)
            };
        }

        private static Dictionary<string, double[]> TopLevelTransforms(IAssemblyDoc asm)
        {
            var map = new Dictionary<string, double[]>();
            foreach (var c in asm.GetComponents(true) as object[] ?? new object[0])
            {
                var comp = (IComponent2)c;
                var t = TransformJson(comp);
                if (t != null) map[comp.Name2] = t.Select(v => (double)v).ToArray();
            }
            return map;
        }

        // Call after the rebuild that follows a new mate. If the mate failed, or put an existing mate in
        // error, removes it again and throws, so a failed add leaves the assembly as it was.
        private void RequireHealthyMate(IModelDoc2 modelDoc, IAssemblyDoc asm, MateSnapshot before, int addStatus)
        {
            var mates = MateFeatures(modelDoc);
            var upset = MateProblems(mates).Where(kv => !before.Problems.ContainsKey(kv.Key)).Select(kv => kv.Value).ToList();
            bool rejected = addStatus > (int)swAddMateError_e.swAddMateError_NoError;
            if (!rejected && upset.Count == 0) return;

            bool over = addStatus == (int)swAddMateError_e.swAddMateError_OverDefinedAssembly
                || upset.Any(u => (string)u["health"] == "over_defined");
            // Only mates that did not exist before this call are ever deleted.
            var added = mates.Where(m => !before.Names.Contains(m.Name)).ToList();
            string addedNames = string.Join(", ", added.Select(m => m.Name));
            foreach (var m in added)
            {
                modelDoc.ClearSelection2(true);
                if (m.Select2(false, 0)) modelDoc.EditDelete();
            }
            modelDoc.ClearSelection2(true);
            modelDoc.EditRebuild3();

            var now = MateFeatures(modelDoc);
            var left = now.Where(m => !before.Names.Contains(m.Name)).Select(m => m.Name).ToList();
            var still = MateProblems(now).Keys.Where(n => !before.Problems.ContainsKey(n)).ToList();
            var after = TopLevelTransforms(asm);
            var moved = before.Transforms.Where(kv =>
            {
                double[] t;
                return !after.TryGetValue(kv.Key, out t) || kv.Value.Where((v, i) => Math.Abs(v - t[i]) > 1e-6).Any();
            }).Select(kv => kv.Key).ToList();

            string msg = over
                ? $"The new mate ({addedNames}) over-defines the assembly: it conflicts with mates already there."
                : $"SolidWorks created the mate ({addedNames}) but could not solve it.";
            if (upset.Count > 0)
                msg += " In error: " + string.Join(", ", upset.Select(u => $"{u["name"]} ({u["health"]})")) + ".";
            if (rejected) msg += $" ErrorStatus={addStatus} (swAddMateError_e).";
            msg += left.Count == 0 ? " It was removed." : $" It could NOT be removed; still in the tree: {string.Join(", ", left)}.";
            if (still.Count > 0) msg += $" Still in error: {string.Join(", ", still)}.";
            if (moved.Count > 0) msg += $" These components moved and were not put back: {string.Join(", ", moved)}.";
            throw new ToolFailed(over ? "MATE_OVER_DEFINED" : "MATE_FAILED", msg);
        }
    }
}
