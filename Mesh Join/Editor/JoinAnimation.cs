using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;

namespace MofTools.MeshJoin.Editor
{
    internal static class JoinAnimation
    {
        private sealed class Edit
        {
            internal VirtualClip Clip;
            internal EditorCurveBinding Old, New;
            internal bool ObjectCurve, Remove;
            internal string Origin;
            internal AnimationCurve FloatCurve;
            internal ObjectReferenceKeyframe[] ObjectKeys;
        }

        internal static Dictionary<string, string> SeparateDrivenShapes(AnimatorServicesContext services, SkinnedMeshRenderer target, SkinnedMeshRenderer source)
        {
            HashSet<string> Driven(SkinnedMeshRenderer renderer)
            {
                var paths = new HashSet<string>(services.ObjectPathRemapper.GetAllPathsForObject(renderer.gameObject));
                paths.Add(services.ObjectPathRemapper.GetVirtualPathForObject(renderer.gameObject));
                return new HashSet<string>(services.ControllerContext.Controllers.Values.SelectMany(c => c.AllReachableNodes())
                    .OfType<VirtualClip>().Distinct().SelectMany(c => c.GetFloatCurveBindings())
                    .Where(b => paths.Contains(b.path) && typeof(Renderer).IsAssignableFrom(b.type) && b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal))
                    .Select(b => b.propertyName.Substring("blendShape.".Length)).Where(n => renderer.sharedMesh.GetBlendShapeIndex(n) >= 0));
            }
            var occupied = new HashSet<string>(new[] { target.sharedMesh, source.sharedMesh }
                .SelectMany(m => Enumerable.Range(0, m.blendShapeCount).Select(m.GetBlendShapeName)));
            var names = new Dictionary<string, string>();
            foreach (string name in Driven(source).Intersect(Driven(target)).OrderBy(n => n, StringComparer.Ordinal))
            {
                string prefix = source.name + "_" + name;
                string available = prefix;
                for (int i = 2; !occupied.Add(available); i++) available = prefix + "_" + i;
                names.Add(name, available);
            }
            return names;
        }

        internal static void Rewrite(AnimatorServicesContext services, SkinnedMeshRenderer target, SkinnedMeshRenderer source, JoinResult result,
            MaterialAnimationMode materialAnimation = MaterialAnimationMode.DoNotOverwrite, bool sourceSps = false)
        {
            if (!Enum.IsDefined(typeof(MaterialAnimationMode), materialAnimation))
                throw new InvalidOperationException(JoinLocalization.Text("マテリアルのアニメーション設定が不正です。", "Invalid material animation setting."));
            var remapper = services.ObjectPathRemapper;
            var targetPaths = new HashSet<string>(remapper.GetAllPathsForObject(target.gameObject));
            var sourcePaths = new HashSet<string>(remapper.GetAllPathsForObject(source.gameObject));
            var destination = remapper.GetVirtualPathForObject(target.gameObject);
            targetPaths.Add(destination); sourcePaths.Add(remapper.GetVirtualPathForObject(source.gameObject));
            var clips = services.ControllerContext.Controllers.Values.SelectMany(c => c.AllReachableNodes()).OfType<VirtualClip>().Distinct().ToArray();
            var edits = new List<Edit>();
            foreach (var clip in clips)
            {
                foreach (var binding in clip.GetObjectCurveBindings())
                    if (clip.GetObjectCurve(binding).Any(k => k.value == source || k.value == source.gameObject || k.value == source.transform))
                        throw new InvalidOperationException(JoinLocalization.Text("アニメーションのオブジェクト参照カーブが、削除する統合元自身を参照しています。自動移行できません。", "An object-reference animation curve references the source object being removed. Automatic migration is not supported."));
                foreach (var binding in clip.GetFloatCurveBindings()) Plan(clip, binding, false);
                foreach (var binding in clip.GetObjectCurveBindings()) Plan(clip, binding, true);
            }
            // Priority is decided per property across every reachable state and layer.
            foreach (var group in edits.Where(e => !e.Remove && e.New.propertyName.StartsWith("material.", StringComparison.Ordinal))
                         .GroupBy(e => e.New.propertyName))
            {
                if (!group.Any(e => e.Origin.StartsWith("source:", StringComparison.Ordinal)) ||
                    !group.Any(e => e.Origin.StartsWith("target:", StringComparison.Ordinal))) continue;
                string losingSide = materialAnimation == MaterialAnimationMode.PreferTarget ? "source:" : "target:";
                foreach (var edit in group.Where(e => e.Origin.StartsWith(losingSide, StringComparison.Ordinal))) edit.Remove = true;
            }
            // Keep strict conflict handling for BlendShapes and material-slot swaps.
            foreach (var group in edits.Where(e => !e.Remove).GroupBy(e => (e.New.propertyName, e.ObjectCurve)))
                if (group.Select(e => e.Origin).Distinct().Count() > 1)
                    throw new InvalidOperationException(JoinLocalization.Text($"アニメーション競合: {destination}/{group.Key.propertyName}へ異なる元プロパティの駆動が集約されます。ステート・レイヤー間の排他性は推測しません。", $"Animation conflict: independent source properties map to {destination}/{group.Key.propertyName}. Exclusivity between states or layers is not assumed."));
            var movedClips = new HashSet<VirtualClip>(edits.Where(e => !e.Remove && sourcePaths.Contains(e.Old.path)).Select(e => e.Clip));
            foreach (var layer in services.ControllerContext.Controllers.Values.SelectMany(c => c.Layers))
            {
                if (layer.AvatarMask == null || layer.StateMachine == null || !layer.StateMachine.AllReachableNodes().OfType<VirtualClip>().Any(movedClips.Contains)) continue;
                var elements = layer.AvatarMask.Elements;
                foreach (string sourcePath in sourcePaths)
                    if (elements.TryGetValue(sourcePath, out float sourceWeight) && elements.TryGetValue(destination, out float targetWeight) && sourceWeight != targetWeight)
                        throw new InvalidOperationException(JoinLocalization.Text("移行元と統合先のAvatarMask設定が異なり、アニメーションの適用範囲を維持できません。", "The source and target AvatarMask settings differ. The animation scope cannot be preserved."));
            }
            // Snapshot all curves before clearing bindings: both sides can exist in the same clip.
            foreach (var edit in edits.Where(e => !e.Remove))
            {
                if (edit.ObjectCurve) edit.ObjectKeys = edit.Clip.GetObjectCurve(edit.Old);
                else edit.FloatCurve = edit.Clip.GetFloatCurve(edit.Old);
            }
            foreach (var edit in edits)
                if (edit.ObjectCurve) edit.Clip.SetObjectCurve(edit.Old, null);
                else edit.Clip.SetFloatCurve(edit.Old, null);
            foreach (var edit in edits.Where(e => !e.Remove))
                if (edit.ObjectCurve) edit.Clip.SetObjectCurve(edit.New, edit.ObjectKeys);
                else edit.Clip.SetFloatCurve(edit.New, edit.FloatCurve);

            void Plan(VirtualClip clip, EditorCurveBinding binding, bool objectCurve)
            {
                bool fromSource = sourcePaths.Contains(binding.path), fromTarget = targetPaths.Contains(binding.path);
                if (!fromSource && !fromTarget) return;
                bool active = binding.type == typeof(GameObject) && binding.propertyName == "m_IsActive";
                bool enabled = typeof(Renderer).IsAssignableFrom(binding.type) && binding.propertyName == "m_Enabled";
                if (fromSource && (active || enabled))
                { edits.Add(new Edit { Clip = clip, Old = binding, Remove = true, ObjectCurve = objectCurve }); return; }
                if (fromTarget && (active || enabled)) return;
                bool rendererBinding = typeof(Renderer).IsAssignableFrom(binding.type);
                if (!rendererBinding)
                {
                    if (fromSource) throw new InvalidOperationException(JoinLocalization.Text($"削除するオブジェクトに未対応のアニメーションがあります: {binding.propertyName}", $"Unsupported animation on the object being removed: {binding.propertyName}"));
                    return;
                }
                var next = binding; next.path = destination; next.type = typeof(SkinnedMeshRenderer);
                if (binding.propertyName.StartsWith("blendShape.", StringComparison.Ordinal))
                {
                    string originalName = binding.propertyName.Substring("blendShape.".Length);
                    string name = originalName;
                    if (fromSource && result.SourceShapeNames != null && result.SourceShapeNames.TryGetValue(name, out var renamed))
                    {
                        name = renamed;
                        next.propertyName = "blendShape." + renamed;
                    }
                    // Post-bake controllers can retain bindings with no matching shape.
                    // Moving one could start driving an unrelated same-named shape on Body.
                    if (result.SourceShapeNames != null && (fromSource ? source : target).sharedMesh.GetBlendShapeIndex(originalName) < 0)
                    {
                        if (fromSource || result.Mesh.GetBlendShapeIndex(name) >= 0)
                            edits.Add(new Edit { Clip = clip, Old = binding, Remove = true, ObjectCurve = objectCurve });
                        return;
                    }
                    if (result.Mesh.GetBlendShapeIndex(name) < 0) throw new InvalidOperationException(JoinLocalization.Text($"アニメーションが存在しないBlendShape「{name}」を参照しています。", $"An animation references a missing BlendShape: {name}."));
                }
                else
                {
                    var slot = Regex.Match(binding.propertyName, @"^m_Materials\.Array\.data\[(\d+)\]$");
                    if (slot.Success)
                    {
                        int index = int.Parse(slot.Groups[1].Value); var map = fromSource ? result.SourceSlots : result.TargetSlots;
                        if (index >= map.Length) throw new InvalidOperationException(JoinLocalization.Text("アニメーションのマテリアルスロットが範囲外です。", "An animated material slot is out of range."));
                        next.propertyName = $"m_Materials.Array.data[{map[index]}]";
                    }
                    else if (binding.propertyName.StartsWith("material.", StringComparison.Ordinal))
                    {
                        // The generated SPS controller drives the baked plug material on its new renderer.
                        bool spsControl = sourceSps && binding.propertyName.StartsWith("material._SPS_", StringComparison.Ordinal);
                        if (!spsControl && materialAnimation == MaterialAnimationMode.DoNotOverwrite)
                        {
                            if (fromSource) edits.Add(new Edit { Clip = clip, Old = binding, Remove = true, ObjectCurve = objectCurve });
                            return;
                        }
                    }
                    else if (fromSource) throw new InvalidOperationException(JoinLocalization.Text($"統合元Rendererの未対応アニメーションです: {binding.propertyName}", $"Unsupported source Renderer animation: {binding.propertyName}"));
                    else return;
                }
                edits.Add(new Edit { Clip = clip, Old = binding, New = next, ObjectCurve = objectCurve, Origin = (fromSource ? "source:" : "target:") + binding.propertyName });
            }
        }
    }
}
