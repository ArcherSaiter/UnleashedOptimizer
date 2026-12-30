using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;

namespace UnleashedOptimizer.Optimizations.MediaUI;

/// <summary>
/// Optimizes visual overlay, fleck, sky, and CellBool mesh updates:
/// 1. OverlayDrawer: empty fast-exit and generous CurrentViewRect frustum culling in DrawAllOverlays.
/// 2. FleckSystemBase&lt;T&gt; (Static, Thrown, Splash): zero-work fast skip on empty Update / Tick / ForceDraw.
/// 3. SkyManager: same-tick/same-map memoization in SkyManagerUpdate for paused/multi-render frames.
/// 4. CellBoolDrawer: cache-friendly row-major index sweep in RegenerateMesh (eliminates CellToIndex multiplies).
/// </summary>
internal static class FastOverlayAndFleckOpt
{
    // --- OverlayDrawer ---
    private static AccessTools.FieldRef<OverlayDrawer, Dictionary<Thing, ThingOverlaysHandle>>? overlayHandlesRef;
    private static AccessTools.FieldRef<OverlayDrawer, Dictionary<Thing, OverlayTypes>>? overlaysToDrawRef;
    private static AccessTools.FieldRef<OverlayDrawer, Vector3>? curOffsetRef;
    private static AccessTools.FieldRef<OverlayDrawer, DrawBatch>? drawBatchRef;

    private static Action<OverlayDrawer, Thing>? renderBurningWickFn;
    private static Action<OverlayDrawer, Thing>? renderNeedsPowerFn;
    private static Action<OverlayDrawer, Thing>? renderPowerOffFn;
    private static Action<OverlayDrawer, Thing>? renderBrokenDownFn;
    private static Action<OverlayDrawer, Thing>? renderOutOfFuelFn;
    private static Action<OverlayDrawer, Thing>? renderForbiddenBigFn;
    private static Action<OverlayDrawer, Thing>? renderForbiddenFn;
    private static Action<OverlayDrawer, Thing>? renderForbiddenRefuelFn;
    private static Action<OverlayDrawer, Thing>? renderQuestionMarkFn;
    private static Action<OverlayDrawer, Thing>? renderRechargineFn;
    private static Action<OverlayDrawer, Thing>? renderForbiddenAtomizerFn;

    // --- FleckSystemBase<T> ---
    private static AccessTools.FieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>>? staticRealtimeRef;
    private static AccessTools.FieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>>? staticGametimeRef;
    private static AccessTools.FieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>>? thrownRealtimeRef;
    private static AccessTools.FieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>>? thrownGametimeRef;
    private static AccessTools.FieldRef<FleckSystemBase<FleckSplash>, List<FleckSplash>>? splashRealtimeRef;
    private static AccessTools.FieldRef<FleckSystemBase<FleckSplash>, List<FleckSplash>>? splashGametimeRef;
    private static bool staticDefsPrewarmed;
    private static bool thrownDefsPrewarmed;
    private static bool splashDefsPrewarmed;

    // --- SkyManager ---
    private sealed class SkyCache
    {
        public bool WasCurrentMap;
        public int LastTick = -1;
        public WeatherDef? LastCurWeather;
        public WeatherDef? LastLastWeather;
        public int LastActiveCondCount = -1;
        public int LastParentCondCount = -1;
    }

    private static AccessTools.FieldRef<SkyManager, Map>? skyMapRef;
    private static readonly ConditionalWeakTable<SkyManager, SkyCache> SkyCaches = new();
    private static int lastSkyMapId = -1;

    // --- CellBoolDrawer ---
    private static AccessTools.FieldRef<CellBoolDrawer, List<Mesh>>? cbMeshesRef;
    private static AccessTools.FieldRef<CellBoolDrawer, int>? cbSizeXRef;
    private static AccessTools.FieldRef<CellBoolDrawer, int>? cbSizeZRef;
    private static AccessTools.FieldRef<CellBoolDrawer, bool>? cbDirtyRef;
    private static AccessTools.FieldRef<CellBoolDrawer, Func<int, Color>>? cbExtraColorRef;
    private static AccessTools.FieldRef<CellBoolDrawer, Func<int, bool>>? cbBoolGetterRef;
    private static Action<CellBoolDrawer, Mesh>? cbFinalizeMeshFn;
    private static Action<CellBoolDrawer, bool>? cbCreateMatFn;
    private static AccessTools.FieldRef<List<Vector3>>? cbVertsRef;
    private static AccessTools.FieldRef<List<int>>? cbTrisRef;
    private static AccessTools.FieldRef<List<Color>>? cbColorsRef;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastOverlayAndFleck).SubId;

        // Sub-patch A: OverlayDrawer.DrawAllOverlays
        overlayHandlesRef = ReflectionUtil.TryFieldRef<OverlayDrawer, Dictionary<Thing, ThingOverlaysHandle>>("overlayHandles");
        overlaysToDrawRef = ReflectionUtil.TryFieldRef<OverlayDrawer, Dictionary<Thing, OverlayTypes>>("overlaysToDraw");
        curOffsetRef = ReflectionUtil.TryFieldRef<OverlayDrawer, Vector3>("curOffset");
        drawBatchRef = ReflectionUtil.TryFieldRef<OverlayDrawer, DrawBatch>("drawBatch");

        renderBurningWickFn = BindOverlayRender("RenderBurningWick");
        renderNeedsPowerFn = BindOverlayRender("RenderNeedsPowerOverlay");
        renderPowerOffFn = BindOverlayRender("RenderPowerOffOverlay");
        renderBrokenDownFn = BindOverlayRender("RenderBrokenDownOverlay");
        renderOutOfFuelFn = BindOverlayRender("RenderOutOfFuelOverlay");
        renderForbiddenBigFn = BindOverlayRender("RenderForbiddenBigOverlay");
        renderForbiddenFn = BindOverlayRender("RenderForbiddenOverlay");
        renderForbiddenRefuelFn = BindOverlayRender("RenderForbiddenRefuelOverlay");
        renderQuestionMarkFn = BindOverlayRender("RenderQuestionMarkOverlay");
        renderRechargineFn = BindOverlayRender("RenderRechargineOverlay");
        renderForbiddenAtomizerFn = BindOverlayRender("RenderForbiddenAtomizerOverlay");

        if (overlayHandlesRef != null && overlaysToDrawRef != null && curOffsetRef != null && drawBatchRef != null
            && renderBurningWickFn != null && renderNeedsPowerFn != null && renderPowerOffFn != null
            && renderBrokenDownFn != null && renderOutOfFuelFn != null && renderForbiddenBigFn != null
            && renderForbiddenFn != null && renderForbiddenRefuelFn != null && renderQuestionMarkFn != null
            && renderRechargineFn != null && renderForbiddenAtomizerFn != null)
        {
            var hOverlay = new Harmony(baseId + ".overlay");
            MethodInfo? mDrawOverlays = AccessTools.DeclaredMethod(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays));
            PatchTarget(hOverlay, mDrawOverlays, nameof(DrawAllOverlaysPrefix));

            if (mDrawOverlays != null)
            {
                var hEmpty = new Harmony(baseId + ".overlay_empty");
                hEmpty.Patch(mDrawOverlays, prefix: new HarmonyMethod(typeof(FastOverlayAndFleckOpt), nameof(DrawAllOverlaysEmptyPrefix)) { priority = Priority.Low });
                CompatManager.RegisterGuard(
                    FeatureId.FastOverlayAndFleck,
                    mDrawOverlays,
                    GuardMode.StepAsideOnLowerPrefix,
                    allowOwnerPrefix: ReflectionUtil.WppOwnerPrefix,
                    subHarmony: hEmpty);
            }
        }

        // Sub-patch B: FleckSystemBase<FleckStatic / FleckThrown / FleckSplash> empty fast skips
        var hFleck = new Harmony(baseId + ".fleck");
        InstallFleckPatches(hFleck);

        // Sub-patch C: SkyManager same-tick memoization
        skyMapRef = ReflectionUtil.TryFieldRef<SkyManager, Map>("map");
        if (skyMapRef != null)
        {
            var hSky = new Harmony(baseId + ".sky");
            PatchTarget(hSky,
                AccessTools.DeclaredMethod(typeof(SkyManager), nameof(SkyManager.SkyManagerUpdate)),
                nameof(SkyManagerUpdatePrefix));
        }

        // Sub-patch D: CellBoolDrawer row-major RegenerateMesh
        cbMeshesRef = ReflectionUtil.TryFieldRef<CellBoolDrawer, List<Mesh>>("meshes");
        cbSizeXRef = ReflectionUtil.TryFieldRef<CellBoolDrawer, int>("mapSizeX");
        cbSizeZRef = ReflectionUtil.TryFieldRef<CellBoolDrawer, int>("mapSizeZ");
        cbDirtyRef = ReflectionUtil.TryFieldRef<CellBoolDrawer, bool>("dirty");
        cbExtraColorRef = ReflectionUtil.TryFieldRef<CellBoolDrawer, Func<int, Color>>("extraColorGetter");
        cbBoolGetterRef = ReflectionUtil.TryFieldRef<CellBoolDrawer, Func<int, bool>>("cellBoolGetter");

        MethodInfo? mFin = AccessTools.DeclaredMethod(typeof(CellBoolDrawer), "FinalizeWorkingDataIntoMesh", new[] { typeof(Mesh) });
        MethodInfo? mMat = AccessTools.DeclaredMethod(typeof(CellBoolDrawer), "CreateMaterialIfNeeded", new[] { typeof(bool) });
        if (mFin != null)
        {
            cbFinalizeMeshFn = (Action<CellBoolDrawer, Mesh>)Delegate.CreateDelegate(typeof(Action<CellBoolDrawer, Mesh>), mFin);
        }
        if (mMat != null)
        {
            cbCreateMatFn = (Action<CellBoolDrawer, bool>)Delegate.CreateDelegate(typeof(Action<CellBoolDrawer, bool>), mMat);
        }

        FieldInfo? fVerts = AccessTools.Field(typeof(CellBoolDrawer), "verts");
        FieldInfo? fTris = AccessTools.Field(typeof(CellBoolDrawer), "tris");
        FieldInfo? fColors = AccessTools.Field(typeof(CellBoolDrawer), "colors");
        if (fVerts != null) cbVertsRef = AccessTools.StaticFieldRefAccess<List<Vector3>>(fVerts);
        if (fTris != null) cbTrisRef = AccessTools.StaticFieldRefAccess<List<int>>(fTris);
        if (fColors != null) cbColorsRef = AccessTools.StaticFieldRefAccess<List<Color>>(fColors);

        if (cbMeshesRef != null && cbSizeXRef != null && cbSizeZRef != null && cbDirtyRef != null
            && cbExtraColorRef != null && cbBoolGetterRef != null && cbFinalizeMeshFn != null && cbCreateMatFn != null
            && cbVertsRef != null && cbTrisRef != null && cbColorsRef != null)
        {
            var hCellBool = new Harmony(baseId + ".cellbool");
            PatchTarget(hCellBool,
                AccessTools.DeclaredMethod(typeof(CellBoolDrawer), nameof(CellBoolDrawer.RegenerateMesh)),
                nameof(RegenerateMeshPrefix));
        }

        GameLifecycleHooks.OnSessionReset += ResetCaches;
    }

    private static Action<OverlayDrawer, Thing>? BindOverlayRender(string methodName)
    {
        MethodInfo? m = AccessTools.DeclaredMethod(typeof(OverlayDrawer), methodName, new[] { typeof(Thing) });
        return m != null ? (Action<OverlayDrawer, Thing>)Delegate.CreateDelegate(typeof(Action<OverlayDrawer, Thing>), m) : null;
    }

    private static void PatchTarget(Harmony subHarmony, MethodInfo? target, string prefixName)
    {
        if (target == null) return;
        subHarmony.Patch(target, prefix: new HarmonyMethod(typeof(FastOverlayAndFleckOpt), prefixName));
        CompatManager.RegisterGuard(FeatureId.FastOverlayAndFleck, target, GuardMode.StepAsideOnConflict, subHarmony: subHarmony);
    }

    private static void ResetCaches()
    {
        staticDefsPrewarmed = false;
        thrownDefsPrewarmed = false;
        splashDefsPrewarmed = false;
        SkyCaches.Clear();
        lastSkyMapId = -1;
    }

    // --- Sub-patch A: OverlayDrawer ---

    private static bool DrawAllOverlaysEmptyPrefix(OverlayDrawer __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastOverlayAndFleck)) return true;

        if (WorldComponent_GravshipController.CutsceneInProgress)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }

        if (overlayHandlesRef!(__instance).Count == 0 && overlaysToDrawRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }

        return true;
    }

    private static bool DrawAllOverlaysPrefix(OverlayDrawer __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastOverlayAndFleck)) return true;

        if (WorldComponent_GravshipController.CutsceneInProgress)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }

        Dictionary<Thing, ThingOverlaysHandle> handles = overlayHandlesRef!(__instance);
        Dictionary<Thing, OverlayTypes> toDraw = overlaysToDrawRef!(__instance);

        if (handles.Count == 0 && toDraw.Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }

        CellRect viewRect = Find.CameraDriver.CurrentViewRect.ExpandedBy(4);

        try
        {
            foreach (KeyValuePair<Thing, ThingOverlaysHandle> kvp in handles)
            {
                Thing t = kvp.Key;
                if (t.Spawned && viewRect.Contains(t.Position) && !t.Fogged())
                {
                    OverlayTypes types = kvp.Value.OverlayTypes;
                    if (types != OverlayTypes.None)
                    {
                        if (toDraw.TryGetValue(t, out OverlayTypes existing))
                        {
                            toDraw[t] = existing | types;
                        }
                        else
                        {
                            toDraw.Add(t, types);
                        }
                    }
                }
            }

            if (toDraw.Count == 0)
            {
                CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
                return false;
            }

            foreach (KeyValuePair<Thing, OverlayTypes> item in toDraw)
            {
                Thing key = item.Key;
                if (!viewRect.Contains(key.Position))
                {
                    continue;
                }

                curOffsetRef!(__instance) = Vector3.zero;
                OverlayTypes value = item.Value;
                if ((value & OverlayTypes.BurningWick) != 0)
                {
                    renderBurningWickFn!(__instance, key);
                }
                else
                {
                    const OverlayTypes powerMask = OverlayTypes.NeedsPower | OverlayTypes.PowerOff;
                    int bitCount = Gen.GetBitCountOf((long)(value & powerMask));
                    float stackOffset = key.RotatedSize.x * 0.25f;
                    curOffsetRef(__instance) = bitCount switch
                    {
                        1 => Vector3.zero,
                        2 => new Vector3(-0.5f * stackOffset, 0f, 0f),
                        3 => new Vector3(-1.5f * stackOffset, 0f, 0f),
                        _ => Vector3.zero
                    };

                    if ((value & OverlayTypes.NeedsPower) != 0) renderNeedsPowerFn!(__instance, key);
                    if ((value & OverlayTypes.PowerOff) != 0) renderPowerOffFn!(__instance, key);
                    if ((value & OverlayTypes.BrokenDown) != 0) renderBrokenDownFn!(__instance, key);
                    if ((value & OverlayTypes.OutOfFuel) != 0) renderOutOfFuelFn!(__instance, key);
                }

                if ((value & OverlayTypes.ForbiddenBig) != 0) renderForbiddenBigFn!(__instance, key);
                if ((value & OverlayTypes.Forbidden) != 0) renderForbiddenFn!(__instance, key);
                if ((value & OverlayTypes.ForbiddenRefuel) != 0) renderForbiddenRefuelFn!(__instance, key);
                if ((value & OverlayTypes.QuestionMark) != 0) renderQuestionMarkFn!(__instance, key);
                if ((value & OverlayTypes.SelfShutdown) != 0 && ModsConfig.BiotechActive) renderRechargineFn!(__instance, key);
                if ((value & OverlayTypes.ForbiddenAtomizer) != 0 && ModsConfig.BiotechActive) renderForbiddenAtomizerFn!(__instance, key);
            }
        }
        finally
        {
            toDraw.Clear();
        }

        drawBatchRef!(__instance).Flush();
        CompatManager.RecordHit(FeatureId.FastOverlayAndFleck);
        return false;
    }

    // --- Sub-patch B: FleckSystemBase<T> empty fast skips ---

    private static void InstallFleckPatches(Harmony hFleck)
    {
        staticRealtimeRef = ReflectionUtil.TryFieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>>("dataRealtime");
        staticGametimeRef = ReflectionUtil.TryFieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>>("dataGametime");
        if (staticRealtimeRef != null && staticGametimeRef != null)
        {
            Type tStatic = typeof(FleckSystemBase<FleckStatic>);
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tStatic, nameof(FleckSystemBase<FleckStatic>.Update), new[] { typeof(float) }), nameof(StaticUpdatePrefix));
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tStatic, nameof(FleckSystemBase<FleckStatic>.Tick)), nameof(StaticTickPrefix));
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tStatic, nameof(FleckSystemBase<FleckStatic>.ForceDraw), new[] { typeof(DrawBatch) }), nameof(StaticForceDrawPrefix));
        }

        thrownRealtimeRef = ReflectionUtil.TryFieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>>("dataRealtime");
        thrownGametimeRef = ReflectionUtil.TryFieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>>("dataGametime");
        if (thrownRealtimeRef != null && thrownGametimeRef != null)
        {
            Type tThrown = typeof(FleckSystemBase<FleckThrown>);
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tThrown, nameof(FleckSystemBase<FleckThrown>.Update), new[] { typeof(float) }), nameof(ThrownUpdatePrefix));
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tThrown, nameof(FleckSystemBase<FleckThrown>.Tick)), nameof(ThrownTickPrefix));
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tThrown, nameof(FleckSystemBase<FleckThrown>.ForceDraw), new[] { typeof(DrawBatch) }), nameof(ThrownForceDrawPrefix));
        }

        splashRealtimeRef = ReflectionUtil.TryFieldRef<FleckSystemBase<FleckSplash>, List<FleckSplash>>("dataRealtime");
        splashGametimeRef = ReflectionUtil.TryFieldRef<FleckSystemBase<FleckSplash>, List<FleckSplash>>("dataGametime");
        if (splashRealtimeRef != null && splashGametimeRef != null)
        {
            Type tSplash = typeof(FleckSystemBase<FleckSplash>);
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tSplash, nameof(FleckSystemBase<FleckSplash>.Update), new[] { typeof(float) }), nameof(SplashUpdatePrefix));
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tSplash, nameof(FleckSystemBase<FleckSplash>.Tick)), nameof(SplashTickPrefix));
            PatchTarget(hFleck, AccessTools.DeclaredMethod(tSplash, nameof(FleckSystemBase<FleckSplash>.ForceDraw), new[] { typeof(DrawBatch) }), nameof(SplashForceDrawPrefix));
        }
    }

    private static bool StaticUpdatePrefix(FleckSystemBase<FleckStatic> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && staticRealtimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        return true;
    }

    private static bool StaticTickPrefix(FleckSystemBase<FleckStatic> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && staticGametimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        return true;
    }

    private static bool StaticForceDrawPrefix(FleckSystemBase<FleckStatic> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && staticDefsPrewarmed
            && staticRealtimeRef!(__instance).Count == 0 && staticGametimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        staticDefsPrewarmed = true;
        return true;
    }

    private static bool ThrownUpdatePrefix(FleckSystemBase<FleckThrown> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && thrownRealtimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        return true;
    }

    private static bool ThrownTickPrefix(FleckSystemBase<FleckThrown> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && thrownGametimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        return true;
    }

    private static bool ThrownForceDrawPrefix(FleckSystemBase<FleckThrown> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && thrownDefsPrewarmed
            && thrownRealtimeRef!(__instance).Count == 0 && thrownGametimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        thrownDefsPrewarmed = true;
        return true;
    }

    private static bool SplashUpdatePrefix(FleckSystemBase<FleckSplash> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && splashRealtimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        return true;
    }

    private static bool SplashTickPrefix(FleckSystemBase<FleckSplash> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && splashGametimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        return true;
    }

    private static bool SplashForceDrawPrefix(FleckSystemBase<FleckSplash> __instance)
    {
        if (CompatManager.IsActive(FeatureId.FastOverlayAndFleck) && splashDefsPrewarmed
            && splashRealtimeRef!(__instance).Count == 0 && splashGametimeRef!(__instance).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }
        splashDefsPrewarmed = true;
        return true;
    }

    // --- Sub-patch C: SkyManager same-tick memoization ---

    private static bool SkyManagerUpdatePrefix(SkyManager __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastOverlayAndFleck)) return true;
        if (Current.ProgramState != ProgramState.Playing) return true;

        Map map = skyMapRef!(__instance);
        Map? curMap = Find.CurrentMap;
        bool isCurMap = ReferenceEquals(map, curMap);
        int mapId = map.uniqueID;
        int tick = Find.TickManager.TicksGame;
        WeatherManager wm = map.weatherManager;
        GameConditionManager gcm = map.gameConditionManager;
        int condCount = gcm.ActiveConditions.Count;
        int parentCondCount = gcm.Parent != null ? gcm.Parent.ActiveConditions.Count : 0;

        SkyCache cache = SkyCaches.GetOrCreateValue(__instance);
        bool shaderMatches = !isCurMap || lastSkyMapId == mapId;
        if (shaderMatches
            && cache.WasCurrentMap == isCurMap
            && tick == cache.LastTick
            && ReferenceEquals(wm.curWeather, cache.LastCurWeather)
            && ReferenceEquals(wm.lastWeather, cache.LastLastWeather)
            && condCount == cache.LastActiveCondCount
            && parentCondCount == cache.LastParentCondCount
            && wm.eventHandler.LiveEventsListForReading.Count == 0
            && map.listerThings.ThingsInGroup(ThingRequestGroup.AffectsSky).Count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastOverlayAndFleck);
            return false;
        }

        if (isCurMap)
        {
            lastSkyMapId = mapId;
        }
        cache.WasCurrentMap = isCurMap;
        cache.LastTick = tick;
        cache.LastCurWeather = wm.curWeather;
        cache.LastLastWeather = wm.lastWeather;
        cache.LastActiveCondCount = condCount;
        cache.LastParentCondCount = parentCondCount;
        CompatManager.RecordHit(FeatureId.FastOverlayAndFleck);
        return true;
    }

    // --- Sub-patch D: CellBoolDrawer row-major RegenerateMesh ---

    private static bool RegenerateMeshPrefix(CellBoolDrawer __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastOverlayAndFleck)) return true;

        List<Mesh> meshes = cbMeshesRef!(__instance);
        for (int i = 0; i < meshes.Count; i++)
        {
            meshes[i].Clear();
        }

        if (meshes.Count < 1)
        {
            meshes.Add(new Mesh { name = "CellBoolDrawer" });
        }

        int meshIdx = 0;
        int quadCount = 0;
        Mesh mesh = meshes[0];
        int sizeX = cbSizeXRef!(__instance);
        int sizeZ = cbSizeZRef!(__instance);
        float y = AltitudeLayer.MapDataOverlay.AltitudeFor();
        bool careAboutVertexColors = false;

        Func<int, bool> getter = cbBoolGetterRef!(__instance);
        Func<int, Color> colorGetter = cbExtraColorRef!(__instance);
        List<Vector3> verts = cbVertsRef!();
        List<int> tris = cbTrisRef!();
        List<Color> colors = cbColorsRef!();

        int idx = 0;
        for (int z = 0; z < sizeZ; z++)
        {
            float z0 = z;
            float z1 = z + 1;
            for (int x = 0; x < sizeX; x++, idx++)
            {
                if (!getter(idx))
                {
                    continue;
                }

                float x0 = x;
                float x1 = x + 1;
                verts.Add(new Vector3(x0, y, z0));
                verts.Add(new Vector3(x0, y, z1));
                verts.Add(new Vector3(x1, y, z1));
                verts.Add(new Vector3(x1, y, z0));

                Color c = colorGetter(idx);
                colors.Add(c);
                colors.Add(c);
                colors.Add(c);
                colors.Add(c);
                if (c != Color.white)
                {
                    careAboutVertexColors = true;
                }

                int v = verts.Count;
                tris.Add(v - 4);
                tris.Add(v - 3);
                tris.Add(v - 2);
                tris.Add(v - 4);
                tris.Add(v - 2);
                tris.Add(v - 1);

                quadCount++;
                if (quadCount >= 16383)
                {
                    cbFinalizeMeshFn!(__instance, mesh);
                    meshIdx++;
                    if (meshes.Count < meshIdx + 1)
                    {
                        meshes.Add(new Mesh { name = "CellBoolDrawer" });
                    }
                    mesh = meshes[meshIdx];
                    quadCount = 0;
                }
            }
        }

        cbFinalizeMeshFn!(__instance, mesh);
        cbCreateMatFn!(__instance, careAboutVertexColors);
        cbDirtyRef!(__instance) = false;

        CompatManager.RecordHit(FeatureId.FastOverlayAndFleck);
        return false;
    }
}
