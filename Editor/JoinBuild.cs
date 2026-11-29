using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.modular_avatar.core;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;
#if MOFTOOLS_VRC_AVATARS
using VRC.SDK3.Avatars.Components;
#endif
using Object = UnityEngine.Object;

[assembly: ExportsPlugin(typeof(MofTools.MeshJoin.Editor.JoinPlugin))]

namespace MofTools.MeshJoin.Editor
{
    public sealed class JoinPlugin : Plugin<JoinPlugin>
    {
        public override string QualifiedName => "dev.moftools.mesh-join";
        public override string DisplayName => "MA Mesh Join by Mof";
        protected override void Configure()
        {
            InPhase(BuildPhase.Resolving).BeforePlugin("nadena.dev.modular-avatar")
                .Run(JoinLocalization.Text("結合先と処理順を確定", "Resolve targets and processing order"), JoinBuild.Prepare);
            InPhase(BuildPhase.Transforming).AfterPlugin("nadena.dev.modular-avatar")
                .BeforePlugin("nadena.dev.modular-avatar.late-transform-stages")
                .WithRequiredExtension(typeof(AnimatorServicesContext), s => s.Run(JoinLocalization.Text("固定削除とメッシュ境界結合", "Delete faces and join mesh boundaries"), JoinBuild.Execute)
                    .PreviewingWith(new FaceDeletionPreview()));
            InPhase(BuildPhase.Optimizing).BeforePlugin("com.anatawa12.avatar-optimizer")
                .WithRequiredExtension(typeof(AnimatorServicesContext), s => s.Run(
                    JoinLocalization.Text("SPSベイク後のメッシュ境界結合", "Join mesh boundaries after SPS baking"), JoinBuild.ExecuteAfterSps));
        }
    }

    internal sealed class JoinState
    {
        internal readonly List<JoinEntry> Entries = new List<JoinEntry>();
        internal readonly Dictionary<SkinnedMeshRenderer, int[]> MaterialMaps = new Dictionary<SkinnedMeshRenderer, int[]>();
        internal readonly HashSet<SkinnedMeshRenderer> PlugRenderers = new HashSet<SkinnedMeshRenderer>();
        internal readonly HashSet<SkinnedMeshRenderer> DeferredTargets = new HashSet<SkinnedMeshRenderer>();
        internal bool Prepared;
    }
    internal sealed class JoinEntry
    {
        internal MeshJoin Settings;
        internal SkinnedMeshRenderer Source, Target;
    }

    internal static class JoinBuild
    {
        internal static void Prepare(BuildContext context)
        {
            MofTools.Editor.ToolDependencies.RequireReady();
            var state = context.GetState<JoinState>();
            var settings = context.AvatarRootObject.GetComponentsInChildren<MeshJoin>(true);
            var sources = new HashSet<GameObject>(settings.Select(s => s.gameObject));
            // GetComponentsInChildren follows hierarchy order; LINQ OrderBy is stable for ties.
            foreach (var join in settings.OrderBy(s => s.Order))
            {
                if (!join.enabled) throw new InvalidOperationException(JoinLocalization.Text("無効な境界結合コンポーネントがあります。処理を止める場合はコンポーネントを取り外してください。", "A Mesh Join component is disabled. Remove the component to exclude it from processing."));
                if (float.IsNaN(join.JoinDistance) || float.IsInfinity(join.JoinDistance) || join.JoinDistance < 0)
                    throw new InvalidOperationException(JoinLocalization.Text("結合距離には0以上の有限値を設定してください。", "Join Distance must be a finite value greater than or equal to zero."));
                var target = JoinReferences.Resolve(join, context.AvatarRootTransform);
                if (sources.Contains(target.gameObject)) throw new InvalidOperationException(JoinLocalization.Text("統合元を別の統合先にする連鎖構成には対応していません。同じ最終統合先を指定してください。", "Chained joins are not supported. Set each source to the same final target."));
                var source = join.GetComponent<SkinnedMeshRenderer>();
                if (!source || !source.sharedMesh) throw new InvalidOperationException(JoinLocalization.Text("統合元にメッシュ付きのSkinnedMeshRendererが必要です。", "The source requires a SkinnedMeshRenderer with a mesh."));
                ValidateCutterOverlap(context.AvatarRootObject, target);
                state.Entries.Add(new JoinEntry { Settings = join, Source = source, Target = target });
                if (!state.MaterialMaps.ContainsKey(target)) state.MaterialMaps.Add(target, Enumerable.Range(0, target.sharedMaterials.Length).ToArray());
            }
            state.Prepared = true;
        }

        internal static void ValidateCutterOverlap(GameObject root, SkinnedMeshRenderer target)
        {
            foreach (var cutter in root.GetComponentsInChildren<ModularAvatarMeshCutter>(true))
                if (cutter.Object?.Get(cutter) == target.gameObject)
                    throw new InvalidOperationException(JoinLocalization.Text($"「{target.name}」を指定するMA Mesh Cutterが残っています。二重削除を防ぐため処理を停止します。初回移行済みか確認してください。", $"An MA Mesh Cutter still targets {target.name}. Processing stopped to prevent duplicate deletion. Check the initial migration."));
            foreach (var changer in root.GetComponentsInChildren<ModularAvatarShapeChanger>(true))
                if (changer.Shapes.Any(s => s.Object?.Get(changer) == target.gameObject && s.ChangeType.ToString().Contains("Delete")))
                    throw new InvalidOperationException(JoinLocalization.Text("統合先へのMA Shape Changerによる面削除は併用できません。", "MA Shape Changer face deletion cannot be combined with this target."));
        }

        internal static void Execute(BuildContext context)
        {
            var state = context.GetState<JoinState>();
            if (!state.Prepared) throw new InvalidOperationException(JoinLocalization.Text("結合前の参照検査が完了していません。", "The target reference validation has not completed."));
            if (state.Entries.Count == 0) return;
            state.PlugRenderers.UnionWith(FindPlugRenderers(context.AvatarRootObject));
            foreach (var entry in state.Entries)
                if (state.PlugRenderers.Contains(entry.Source) || state.PlugRenderers.Contains(entry.Target))
                    state.DeferredTargets.Add(entry.Target);
            ExecuteEntries(context, state, false);
        }

        private static IEnumerable<SkinnedMeshRenderer> FindPlugRenderers(GameObject root)
        {
            foreach (var component in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (!component || component.GetType().FullName != "VF.Component.VRCFuryHapticPlug") continue;
                using (var serialized = new SerializedObject(component))
                {
                    var renderers = serialized.FindProperty("configureTpsMesh");
                    if (renderers == null || !renderers.isArray) continue;
                    for (int i = 0; i < renderers.arraySize; i++)
                        if (renderers.GetArrayElementAtIndex(i).objectReferenceValue is SkinnedMeshRenderer renderer)
                            yield return renderer;
                }
            }
        }

        internal static void ExecuteAfterSps(BuildContext context)
        {
            var state = context.GetState<JoinState>();
            if (state.DeferredTargets.Count == 0) return;

            // Check before changing any of the meshes queued for the post-SPS pass.
            var root = context.AvatarRootObject;
            if (!HasVrcFuryBuildMarker(root))
            {
                var pendingRenderers = new HashSet<SkinnedMeshRenderer>(FindPlugRenderers(root));
                if (state.Entries.Any(e => state.DeferredTargets.Contains(e.Target) &&
                    (pendingRenderers.Contains(e.Source) || pendingRenderers.Contains(e.Target))))
                    throw new InvalidOperationException(SpsBakeRequiredMessage());
            }
            ExecuteEntries(context, state, true);
        }

        private static bool HasVrcFuryBuildMarker(GameObject root) =>
            root.GetComponents<MonoBehaviour>().Any(c => c && c.GetType().FullName == "VF.Model.VRCFuryTest");

        private static string SpsBakeRequiredMessage() => JoinLocalization.Text(
            "SPS Plugのベイクが必要なため、対象メッシュの結合を開始できません。確認用コピーは Tools > VRCFury > Build an Editor Test Copy で作成してください。",
            "The affected meshes require SPS baking before they can be joined. Use Tools > VRCFury > Build an Editor Test Copy to create a preview copy.");

        private static void ExecuteEntries(BuildContext context, JoinState state, bool afterSps)
        {
            foreach (var entry in state.Entries.Where(e => state.DeferredTargets.Contains(e.Target) == afterSps))
            {
                if (!entry.Source || !entry.Target || !entry.Settings) throw new InvalidOperationException(JoinLocalization.Text("先行プラグインによって統合対象が削除されました。", "An earlier plugin removed a mesh join object."));
                ValidateSourceComponents(entry);
                var settings = entry.Settings; var source = entry.Source; var target = entry.Target;
                bool sourceSps = afterSps && state.PlugRenderers.Contains(source);
                bool targetSps = afterSps && state.PlugRenderers.Contains(target);
                if (sourceSps && targetSps)
                    throw new InvalidOperationException(JoinLocalization.Text("別々のSPS対象を同じRendererへ統合すると、両方のベイク頂点番号と独立したSPS制御を保持できません。", "Two separately baked SPS renderers cannot share vertex IDs and independent SPS controls on one renderer."));
                var contactTargets = ValidateReferences(context.AvatarRootObject, entry, sourceSps);
                int originalSlot = settings.MaterialSlot;
                var slots = state.MaterialMaps[target];
                if (settings.DeleteFaces && (originalSlot < 0 || originalSlot >= slots.Length)) throw new InvalidOperationException(JoinLocalization.Text("削除する元マテリアルスロットが範囲外です。", "The original material slot selected for deletion is out of range."));
                JoinResult result;
                var animator = context.Extension<AnimatorServicesContext>();
                var names = sourceSps || targetSps ? JoinAnimation.SeparateDrivenShapes(animator, target, source) : null;
                try
                {
                    if (settings.DeleteFaces) settings.MaterialSlot = slots[originalSlot];
                    result = BoundaryJoin.Merge(target, source, settings, sourceSps, targetSps, names);
                }
                finally { settings.MaterialSlot = originalSlot; }
                try
                {
                    JoinAnimation.Rewrite(animator, target, source, result, settings.MaterialAnimation, sourceSps);
                    UpdateDescriptor(context.AvatarRootObject, source, target, result);
                    target.sharedMesh = result.Mesh; target.bones = result.Bones; target.sharedMaterials = result.Materials;
                    foreach (var weight in result.InitialWeights) target.SetBlendShapeWeight(result.Mesh.GetBlendShapeIndex(weight.Key), weight.Value);
                    if (!targetSps) ApplyRendererSettings(source, target);
                    if (sourceSps)
                    {
                        foreach (var reference in contactTargets)
                        {
                            using var serialized = new SerializedObject(reference.receiver);
                            serialized.FindProperty(reference.path).objectReferenceValue = target;
                            serialized.ApplyModifiedPropertiesWithoutUndo();
                        }
                        state.PlugRenderers.Add(target);
                    }
                    state.MaterialMaps[target] = slots.Select(i => result.TargetSlots[i]).ToArray();
                    context.AssetSaver.SaveAsset(result.Mesh);
                    Debug.Log(JoinLocalization.Text($"MofTools: {source.name} → {target.name}: 境界{result.MatchedVertices}頂点、実結合{result.WeldedVertices}頂点。", $"MofTools: {source.name} → {target.name}: {result.MatchedVertices} boundary vertices matched, {result.WeldedVertices} vertices physically welded."), target);
                    if (result.PreservedDegenerateFaces > 0)
                        Debug.LogWarning(JoinLocalization.Text($"MofTools: 結合対象外の退化面{result.PreservedDegenerateFaces}枚は境界判定から除外し、面・属性・BlendShapeを出力に保持しました。",
                            $"MofTools: {result.PreservedDegenerateFaces} degenerate faces outside the join boundary were excluded from boundary detection. Their triangles, attributes and BlendShapes were preserved."), target);
                    if (result.UnmatchedVertices > 0) Debug.LogWarning(JoinLocalization.Text($"MofTools: 距離外または対応辺がない境界{result.UnmatchedVertices}頂点は結合せず保持しました。", $"MofTools: {result.UnmatchedVertices} boundary vertices are out of range or lack matching edges. They were preserved without joining."), target);
                    foreach (Transform child in source.transform.Cast<Transform>().ToArray()) child.SetParent(source.transform.parent, true);
                    Object.DestroyImmediate(source.gameObject);
                }
                catch { if (target.sharedMesh != result.Mesh) Object.DestroyImmediate(result.Mesh); throw; }
            }
        }

        private static void ValidateSourceComponents(JoinEntry entry)
        {
            foreach (var component in entry.Source.GetComponents<Component>())
            {
                if (!component) throw new InvalidOperationException(JoinLocalization.Text("統合元にMissing Scriptがあります。", "The source has a missing script."));
                if (component is Transform || component is SkinnedMeshRenderer || component is MeshJoin || component is ModularAvatarMeshSettings) continue;
                throw new InvalidOperationException(JoinLocalization.Text($"統合元の「{component.GetType().Name}」を保持・移行できないため、削除せず停止します。", $"The source component {component.GetType().Name} cannot be preserved or migrated. Processing stopped without deleting it."));
            }
            if (entry.Source.GetComponent<Cloth>()) throw new InvalidOperationException(JoinLocalization.Text("Clothのあるメッシュには対応していません。", "Meshes with Cloth are not supported."));
        }

        private static List<(Component receiver, string path)> ValidateReferences(GameObject root, JoinEntry entry, bool sourceSps)
        {
            var contactTargets = new List<(Component, string)>();
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (!component || component is Transform || component.gameObject == entry.Source.gameObject || component is AvatarTagComponent || component is MeshJoin) continue;
                using var so = new SerializedObject(component); var iterator = so.GetIterator();
                while (iterator.Next(true))
                {
                    if (iterator.propertyType != SerializedPropertyType.ObjectReference) continue;
                    var obj = iterator.objectReferenceValue;
                    if (obj != entry.Source && obj != entry.Source.gameObject && obj != entry.Source.transform) continue;
                    if (sourceSps && obj == entry.Source &&
                        component.GetType().FullName == "VRC.SDK3.Dynamics.Contact.Components.VRCContactReceiver" &&
                        iterator.propertyPath.StartsWith("shaderTargetRenderers.Array.data[", StringComparison.Ordinal))
                    {
                        contactTargets.Add((component, iterator.propertyPath));
                        continue;
                    }
                    if (sourceSps && obj == entry.Source && component.GetType().FullName == "VF.Component.VRCFuryHapticPlug" &&
                        iterator.propertyPath.StartsWith("configureTpsMesh.Array.data[", StringComparison.Ordinal))
                    {
                        // Some SDK paths retain editor-only components until the final strip.
                        if (HasVrcFuryBuildMarker(root))
                        {
                            contactTargets.Add((component, iterator.propertyPath));
                            continue;
                        }
                        throw new InvalidOperationException(SpsBakeRequiredMessage());
                    }
#if MOFTOOLS_VRC_AVATARS
                    if (component is VRCAvatarDescriptor && obj == entry.Source &&
                        (iterator.propertyPath == "VisemeSkinnedMesh" || iterator.propertyPath == "customEyeLookSettings.eyelidsSkinnedMesh")) continue;
#endif
                    throw new InvalidOperationException(JoinLocalization.Text($"削除する統合元への未対応参照: {component.name}/{component.GetType().Name}.{iterator.propertyPath}。元オブジェクトは削除しません。", $"Unsupported reference to the source: {component.name}/{component.GetType().Name}.{iterator.propertyPath}. The source object will not be removed."));
                }
            }
            return contactTargets;
        }

        private static void UpdateDescriptor(GameObject root, SkinnedMeshRenderer source, SkinnedMeshRenderer target, JoinResult result)
        {
#if MOFTOOLS_VRC_AVATARS
            foreach (var descriptor in root.GetComponentsInChildren<VRCAvatarDescriptor>(true))
            {
                string SourceName(string name) => name != null && result.SourceShapeNames != null && result.SourceShapeNames.TryGetValue(name, out var renamed) ? renamed : name;
                if (descriptor.VisemeSkinnedMesh == source)
                {
                    descriptor.VisemeSkinnedMesh = target;
                    if (result.SourceShapeNames?.Count > 0)
                    {
                        descriptor.MouthOpenBlendShapeName = SourceName(descriptor.MouthOpenBlendShapeName);
                        if (descriptor.VisemeBlendShapes != null) descriptor.VisemeBlendShapes = descriptor.VisemeBlendShapes.Select(SourceName).ToArray();
                    }
                }
                if (descriptor.customEyeLookSettings.eyelidsSkinnedMesh != source && descriptor.customEyeLookSettings.eyelidsSkinnedMesh != target) continue;
                var previous = descriptor.customEyeLookSettings.eyelidsSkinnedMesh.sharedMesh;
                var indices = descriptor.customEyeLookSettings.eyelidsBlendshapes;
                for (int i = 0; i < indices.Length; i++)
                    if (indices[i] >= 0)
                    {
                        if (indices[i] >= previous.blendShapeCount) throw new InvalidOperationException(JoinLocalization.Text("まぶたのBlendShape番号が範囲外です。", "An eyelid BlendShape index is out of range."));
                        var name = previous.GetBlendShapeName(indices[i]);
                        if (descriptor.customEyeLookSettings.eyelidsSkinnedMesh == source) name = SourceName(name);
                        indices[i] = result.Mesh.GetBlendShapeIndex(name);
                    }
                descriptor.customEyeLookSettings.eyelidsSkinnedMesh = target;
            }
#endif
        }

        private static void ApplyRendererSettings(SkinnedMeshRenderer source, SkinnedMeshRenderer target)
        {
            var anchor = source.probeAnchor; var bone = source.rootBone;
            if (anchor == source.transform || bone == source.transform)
            {
                Debug.LogWarning(JoinLocalization.Text("MofTools: 追加側のアンカーまたはRoot Boneが削除対象自身のため、統合先のアンカー・Root Bone・Boundsを保持しました。", "MofTools: The source anchor or Root Bone references the source object itself. The target anchor, Root Bone and Bounds were preserved."), target);
                return;
            }
            target.probeAnchor = anchor;
            if (bone)
            { target.rootBone = bone; target.localBounds = source.localBounds; }
            else
            {
                target.rootBone = null;
                var conversion = target.transform.worldToLocalMatrix * source.transform.localToWorldMatrix;
                var bounds = source.localBounds; var transformed = new Bounds(conversion.MultiplyPoint3x4(bounds.center), Vector3.zero);
                for (int x = -1; x <= 1; x += 2) for (int y = -1; y <= 1; y += 2) for (int z = -1; z <= 1; z += 2)
                    transformed.Encapsulate(conversion.MultiplyPoint3x4(bounds.center + Vector3.Scale(bounds.extents, new Vector3(x, y, z))));
                target.localBounds = transformed;
            }
        }
    }
}
