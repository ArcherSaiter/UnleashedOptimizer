using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnleashedOptimizer.Core;
using UnityEngine;
using Verse;
using Verse.AI.Group;
using Verse.Sound;

namespace UnleashedOptimizer.Optimizations.MediaUI;

/// <summary>
/// Optimizes RimWorld's sound managers and per-frame audio update loops:
/// 1. SampleOneShotManager: zero-alloc voice counting and O(N) sample cleanup compaction.
/// 2. SustainerManager: zero-alloc / empty-fast-path UpdateAllSustainerScopes.
/// 3. SubSustainer: caches Time.realtimeSinceStartup and O(1) swapless indexed removal.
/// 4. Sample: caches IsAmbient per SoundDef and skips OncePerSample paramMapping scans.
/// 5. MusicManagerPlay: fast zero-source exit and tick/camera memoization for UpdateMusicFadeout.
/// </summary>
internal static class FastSoundEngineOpt
{
    private static AccessTools.FieldRef<SampleOneShotManager, List<SampleOneShot>>? oneShotSamplesRef;
    private static Func<SampleOneShotManager, SubSoundDef, SampleOneShot?>? leastImportantSubDefFn;

    private static AccessTools.FieldRef<SustainerManager, List<Sustainer>>? allSustainersRef;
    private static readonly Dictionary<SoundDef, List<Sustainer>> ScratchPerDef = new(16);
    private static readonly List<List<Sustainer>> ScratchBuckets = new(16);
    private static readonly Stack<List<Sustainer>> BucketPool = new(16);
    private static readonly Comparison<Sustainer> SortByCamDist =
        static (a, b) => a.CameraDistanceSquared.CompareTo(b.CameraDistanceSquared);

    private static AccessTools.FieldRef<SubSustainer, List<SampleSustainer>>? subSustainerSamplesRef;
    private static AccessTools.FieldRef<SubSustainer, float>? nextSampleStartTimeRef;
    private static Action<SubSustainer, float>? startSampleFn;

    private static AccessTools.FieldRef<Sample, bool>? mappingsAppliedRef;
    private static readonly ConcurrentDictionary<SoundDef, bool> IsAmbientCache = new();
    private static readonly ConcurrentDictionary<SubSoundDef, bool> HasContinuousMappingCache = new();

    private static AccessTools.FieldRef<MusicManagerPlay, float>? fadeinFactorRef;
    private static AccessTools.FieldRef<MusicManagerPlay, float>? musicOverridenFadeRef;
    private static AccessTools.FieldRef<MusicManagerPlay, float>? fadeInDurationRef;
    private static AccessTools.FieldRef<MusicManagerPlay, float>? fadeInStartedRef;
    private static Func<MusicManagerPlay, Vector3, FloatRange, Camera, float>? getFadeFactorFn;
    private static Map? cachedMusicMap;
    private static int cachedMusicTick = -1;
    private static Vector3 cachedMusicCamPos;
    private static float cachedMusicFadeFactor = 1f;

    public static void Install(Harmony harmony)
    {
        string baseId = FeatureRegistry.Get(FeatureId.FastSoundEngine).SubId;

        // Sub-patch A: SampleOneShotManager
        oneShotSamplesRef = ReflectionUtil.TryFieldRef<SampleOneShotManager, List<SampleOneShot>>("samples");
        MethodInfo? mLeast = AccessTools.DeclaredMethod(typeof(SampleOneShotManager), "LeastImportantOf", new[] { typeof(SubSoundDef) });
        if (mLeast != null)
        {
            leastImportantSubDefFn = (Func<SampleOneShotManager, SubSoundDef, SampleOneShot?>)Delegate.CreateDelegate(
                typeof(Func<SampleOneShotManager, SubSoundDef, SampleOneShot?>), mLeast);
        }

        if (oneShotSamplesRef != null && leastImportantSubDefFn != null)
        {
            var hOneShot = new Harmony(baseId + ".oneshot");
            PatchTarget(hOneShot,
                AccessTools.DeclaredMethod(typeof(SampleOneShotManager), nameof(SampleOneShotManager.CanAddPlayingOneShot), new[] { typeof(SoundDef), typeof(SoundInfo) }),
                nameof(CanAddPlayingOneShotPrefix));
            PatchTarget(hOneShot,
                AccessTools.DeclaredMethod(typeof(SampleOneShotManager), nameof(SampleOneShotManager.TryAddPlayingOneShot), new[] { typeof(SampleOneShot) }),
                nameof(TryAddPlayingOneShotPrefix));
            PatchTarget(hOneShot,
                AccessTools.DeclaredMethod(typeof(SampleOneShotManager), nameof(SampleOneShotManager.SampleOneShotManagerUpdate)),
                nameof(SampleOneShotManagerUpdatePrefix));
        }

        // Sub-patch B: SustainerManager
        allSustainersRef = ReflectionUtil.TryFieldRef<SustainerManager, List<Sustainer>>("allSustainers");
        if (allSustainersRef != null)
        {
            var hSustainer = new Harmony(baseId + ".sustainer");
            PatchTarget(hSustainer,
                AccessTools.DeclaredMethod(typeof(SustainerManager), nameof(SustainerManager.UpdateAllSustainerScopes)),
                nameof(UpdateAllSustainerScopesPrefix));
        }

        // Sub-patch C: SubSustainer
        subSustainerSamplesRef = ReflectionUtil.TryFieldRef<SubSustainer, List<SampleSustainer>>("samples");
        nextSampleStartTimeRef = ReflectionUtil.TryFieldRef<SubSustainer, float>("nextSampleStartTime");
        MethodInfo? mStartSample = AccessTools.DeclaredMethod(typeof(SubSustainer), "StartSample", new[] { typeof(float) });
        if (mStartSample != null)
        {
            startSampleFn = (Action<SubSustainer, float>)Delegate.CreateDelegate(typeof(Action<SubSustainer, float>), mStartSample);
        }

        if (subSustainerSamplesRef != null && nextSampleStartTimeRef != null && startSampleFn != null)
        {
            var hSubSust = new Harmony(baseId + ".subsustainer");
            PatchTarget(hSubSust,
                AccessTools.DeclaredMethod(typeof(SubSustainer), nameof(SubSustainer.SubSustainerUpdate)),
                nameof(SubSustainerUpdatePrefix));
        }

        // Sub-patch D: Sample
        mappingsAppliedRef = ReflectionUtil.TryFieldRef<Sample, bool>("mappingsApplied");
        var hSample = new Harmony(baseId + ".sample");
        MethodInfo? mIsAmbient = AccessTools.DeclaredPropertyGetter(typeof(Sample), nameof(Sample.IsAmbient));
        if (mIsAmbient != null)
        {
            PatchTarget(hSample, mIsAmbient, nameof(GetIsAmbientPrefix));
        }
        if (mappingsAppliedRef != null)
        {
            PatchTarget(hSample,
                AccessTools.DeclaredMethod(typeof(Sample), nameof(Sample.ApplyMappedParameters)),
                nameof(ApplyMappedParametersPrefix));
        }

        // Sub-patch E: MusicManagerPlay
        fadeinFactorRef = ReflectionUtil.TryFieldRef<MusicManagerPlay, float>("fadeinFactor");
        musicOverridenFadeRef = ReflectionUtil.TryFieldRef<MusicManagerPlay, float>("musicOverridenFadeFactor");
        fadeInDurationRef = ReflectionUtil.TryFieldRef<MusicManagerPlay, float>("fadeInDuration");
        fadeInStartedRef = ReflectionUtil.TryFieldRef<MusicManagerPlay, float>("fadeInStarted");
        MethodInfo? mGetFade = AccessTools.DeclaredMethod(typeof(MusicManagerPlay), "GetFadeFactor",
            new[] { typeof(Vector3), typeof(FloatRange), typeof(Camera) });
        if (mGetFade != null)
        {
            getFadeFactorFn = (Func<MusicManagerPlay, Vector3, FloatRange, Camera, float>)Delegate.CreateDelegate(
                typeof(Func<MusicManagerPlay, Vector3, FloatRange, Camera, float>), mGetFade);
        }

        if (fadeinFactorRef != null && musicOverridenFadeRef != null && fadeInDurationRef != null &&
            fadeInStartedRef != null && getFadeFactorFn != null)
        {
            var hMusic = new Harmony(baseId + ".music");
            PatchTarget(hMusic,
                AccessTools.DeclaredMethod(typeof(MusicManagerPlay), "UpdateMusicFadeout"),
                nameof(UpdateMusicFadeoutPrefix));
        }

        GameLifecycleHooks.OnSessionReset += ResetCaches;
    }

    private static void PatchTarget(Harmony subHarmony, MethodInfo? target, string prefixName)
    {
        if (target == null) return;
        subHarmony.Patch(target, prefix: new HarmonyMethod(typeof(FastSoundEngineOpt), prefixName));
        CompatManager.RegisterGuard(FeatureId.FastSoundEngine, target, GuardMode.StepAsideOnConflict, subHarmony: subHarmony);
    }

    private static void ResetCaches()
    {
        IsAmbientCache.Clear();
        HasContinuousMappingCache.Clear();
        cachedMusicMap = null;
        cachedMusicTick = -1;
        cachedMusicCamPos = default;
        cachedMusicFadeFactor = 1f;
    }

    // --- Sub-patch A: SampleOneShotManager ---

    private static bool CanAddPlayingOneShotPrefix(SampleOneShotManager __instance, SoundDef def, SoundInfo info, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastSoundEngine)) return true;

        if (!SoundDefHelper.CorrectContextNow(def, info.Maker.Map))
        {
            __result = false;
            CompatManager.RecordHit(FeatureId.FastSoundEngine);
            return false;
        }

        int maxSim = def.MaxSimultaneousSamples;
        if (maxSim <= 0)
        {
            __result = false;
            CompatManager.RecordHit(FeatureId.FastSoundEngine);
            return false;
        }

        List<SampleOneShot> list = oneShotSamplesRef!(__instance);
        int count = 0;
        float now = Time.realtimeSinceStartup;
        int frame = Time.frameCount;
        for (int i = 0; i < list.Count; i++)
        {
            SampleOneShot s = list[i];
            if (s.subDef.parentDef == def && (now - s.startRealTime < 0.05f || s.startFrame == frame))
            {
                count++;
                if (count >= maxSim)
                {
                    __result = false;
                    CompatManager.RecordHit(FeatureId.FastSoundEngine);
                    return false;
                }
            }
        }

        __result = true;
        CompatManager.RecordHit(FeatureId.FastSoundEngine);
        return false;
    }

    private static bool TryAddPlayingOneShotPrefix(SampleOneShotManager __instance, SampleOneShot newSample)
    {
        if (!CompatManager.IsActive(FeatureId.FastSoundEngine)) return true;

        List<SampleOneShot> list = oneShotSamplesRef!(__instance);
        SubSoundDef targetSubDef = newSample.subDef;
        int maxVoices = targetSubDef.parentDef.maxVoices;
        int count = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].subDef.IsSameOrHasSameTag(targetSubDef))
            {
                count++;
                if (count >= maxVoices)
                {
                    SampleOneShot? least = leastImportantSubDefFn!(__instance, targetSubDef);
                    if (least != null)
                    {
                        if (least.source != null)
                        {
                            least.source.Stop();
                        }
                        list.Remove(least);
                    }
                    break;
                }
            }
        }

        list.Add(newSample);
        CompatManager.RecordHit(FeatureId.FastSoundEngine);
        return false;
    }

    private static bool SampleOneShotManagerUpdatePrefix(SampleOneShotManager __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSoundEngine)) return true;

        List<SampleOneShot> list = oneShotSamplesRef!(__instance);
        int count = list.Count;
        if (count == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastSoundEngine);
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            list[i].Update();
        }

        bool isPaused = Current.ProgramState == ProgramState.Playing && Find.TickManager.Paused;
        int write = 0;
        for (int i = 0; i < list.Count; i++)
        {
            SampleOneShot s = list[i];
            AudioSource src = s.source;
            bool finished = src == null
                || (!src.isPlaying && (!s.subDef.tempoAffectedByGameSpeed || !isPaused))
                || !SoundDefHelper.CorrectContextNow(s.subDef.parentDef, s.Map);

            if (finished)
            {
                if (src != null && src.isPlaying)
                {
                    src.Stop();
                }
                s.SampleCleanup();
            }
            else
            {
                if (write != i)
                {
                    list[write] = s;
                }
                write++;
            }
        }

        if (write < list.Count)
        {
            list.RemoveRange(write, list.Count - write);
        }

        CompatManager.RecordHit(FeatureId.FastSoundEngine);
        return false;
    }

    // --- Sub-patch B: SustainerManager ---

    private static bool UpdateAllSustainerScopesPrefix(SustainerManager __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSoundEngine)) return true;

        List<Sustainer> all = allSustainersRef!(__instance);
        int total = all.Count;
        if (total == 0)
        {
            CompatManager.RecordSkip(FeatureId.FastSoundEngine);
            return false;
        }

        if (total == 1)
        {
            Sustainer s = all[0];
            if (s.def.maxVoices > 0)
            {
                s.scopeFader.inScope = true;
            }
            else
            {
                s.scopeFader.inScope = false;
                s.scopeFader.inScopePercent = 0f;
            }
            CompatManager.RecordHit(FeatureId.FastSoundEngine);
            return false;
        }

        ScratchPerDef.Clear();
        ScratchBuckets.Clear();

        for (int i = 0; i < total; i++)
        {
            Sustainer s = all[i];
            SoundDef def = s.def;
            if (!ScratchPerDef.TryGetValue(def, out List<Sustainer>? bucket))
            {
                bucket = BucketPool.Count > 0 ? BucketPool.Pop() : new List<Sustainer>(4);
                ScratchPerDef[def] = bucket;
                ScratchBuckets.Add(bucket);
            }
            bucket.Add(s);
        }

        for (int b = 0; b < ScratchBuckets.Count; b++)
        {
            List<Sustainer> bucket = ScratchBuckets[b];
            int bucketCount = bucket.Count;
            int maxVoices = bucket[0].def.maxVoices;

            if (bucketCount < maxVoices)
            {
                for (int j = 0; j < bucketCount; j++)
                {
                    bucket[j].scopeFader.inScope = true;
                }
            }
            else
            {
                for (int k = 0; k < bucketCount; k++)
                {
                    bucket[k].scopeFader.inScope = false;
                }
                bucket.Sort(SortByCamDist);
                int activated = 0;
                for (int l = 0; l < bucketCount; l++)
                {
                    bucket[l].scopeFader.inScope = true;
                    activated++;
                    if (activated >= maxVoices)
                    {
                        break;
                    }
                }
                for (int m = 0; m < bucketCount; m++)
                {
                    Sustainer item = bucket[m];
                    if (!item.scopeFader.inScope)
                    {
                        item.scopeFader.inScopePercent = 0f;
                    }
                }
            }

            bucket.Clear();
            BucketPool.Push(bucket);
        }

        ScratchPerDef.Clear();
        ScratchBuckets.Clear();
        CompatManager.RecordHit(FeatureId.FastSoundEngine);
        return false;
    }

    // --- Sub-patch C: SubSustainer ---

    private static bool SubSustainerUpdatePrefix(SubSustainer __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSoundEngine)) return true;

        List<SampleSustainer> samples = subSustainerSamplesRef!(__instance);
        float now = Time.realtimeSinceStartup;

        for (int num = samples.Count - 1; num >= 0; num--)
        {
            SampleSustainer s = samples[num];
            if (now > s.scheduledEndTime)
            {
                samples.RemoveAt(num);
                s.SampleCleanup();
            }
        }

        if (now > nextSampleStartTimeRef!(__instance))
        {
            startSampleFn!(__instance, 0f);
        }

        for (int i = 0; i < samples.Count; i++)
        {
            samples[i].Update();
        }

        CompatManager.RecordHit(FeatureId.FastSoundEngine);
        return false;
    }

    // --- Sub-patch D: Sample ---

    private static bool GetIsAmbientPrefix(Sample __instance, ref bool __result)
    {
        if (!CompatManager.IsActive(FeatureId.FastSoundEngine)) return true;

        SoundDef? def = __instance.subDef?.parentDef;
        if (def == null)
        {
            __result = false;
            return false;
        }

        if (IsAmbientCache.TryGetValue(def, out bool cached))
        {
            __result = cached;
            CompatManager.RecordHit(FeatureId.FastSoundEngine);
            return false;
        }

        bool isAmbient = false;
        List<SubSoundDef> subSounds = def.subSounds;
        for (int i = 0; i < subSounds.Count && !isAmbient; i++)
        {
            List<SoundParameterMapping> mappings = subSounds[i].paramMappings;
            for (int j = 0; j < mappings.Count; j++)
            {
                if (mappings[j].inParam is SoundParamSource_AmbientVolume)
                {
                    isAmbient = true;
                    break;
                }
            }
        }

        IsAmbientCache.TryAdd(def, isAmbient);
        __result = isAmbient;
        CompatManager.RecordHit(FeatureId.FastSoundEngine);
        return false;
    }

    private static bool ApplyMappedParametersPrefix(Sample __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSoundEngine)) return true;

        SubSoundDef? subDef = __instance.subDef;
        if (subDef == null) return true;

        ref bool applied = ref mappingsAppliedRef!(__instance);
        if (!applied)
        {
            List<SoundParameterMapping> mappings = subDef.paramMappings;
            for (int i = 0; i < mappings.Count; i++)
            {
                mappings[i].Apply(__instance);
            }
            applied = true;
            CompatManager.RecordHit(FeatureId.FastSoundEngine);
            return false;
        }

        if (!HasContinuousMappings(subDef))
        {
            CompatManager.RecordSkip(FeatureId.FastSoundEngine);
            return false;
        }

        List<SoundParameterMapping> list = subDef.paramMappings;
        for (int i = 0; i < list.Count; i++)
        {
            SoundParameterMapping m = list[i];
            if (m.paramUpdateMode != SoundParamUpdateMode.OncePerSample)
            {
                m.Apply(__instance);
            }
        }
        CompatManager.RecordHit(FeatureId.FastSoundEngine);
        return false;
    }

    private static bool HasContinuousMappings(SubSoundDef subDef)
    {
        if (HasContinuousMappingCache.TryGetValue(subDef, out bool hasContinuous))
        {
            return hasContinuous;
        }

        bool found = false;
        List<SoundParameterMapping> list = subDef.paramMappings;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].paramUpdateMode != SoundParamUpdateMode.OncePerSample)
            {
                found = true;
                break;
            }
        }

        HasContinuousMappingCache.TryAdd(subDef, found);
        return found;
    }

    // --- Sub-patch E: MusicManagerPlay ---

    private static bool UpdateMusicFadeoutPrefix(MusicManagerPlay __instance)
    {
        if (!CompatManager.IsActive(FeatureId.FastSoundEngine)) return true;

        float fadeStarted = fadeInStartedRef!(__instance);
        fadeinFactorRef!(__instance) = fadeStarted != 0f
            ? Mathf.Clamp01(Mathf.InverseLerp(fadeStarted, fadeStarted + fadeInDurationRef!(__instance), Time.time))
            : 1f;

        Map? currentMap = Find.CurrentMap;
        if (currentMap == null || WorldRendererUtility.WorldSelected || (Current.ProgramState == ProgramState.Playing && Find.TickManager.Paused))
        {
            musicOverridenFadeRef!(__instance) = 1f;
            CompatManager.RecordSkip(FeatureId.FastSoundEngine);
            return false;
        }

        List<Thing> instruments = currentMap.listerThings.ThingsInGroup(ThingRequestGroup.MusicalInstrument);
        List<Thing> musicSources = currentMap.listerThings.ThingsInGroup(ThingRequestGroup.MusicSource);
        List<Lord> lords = currentMap.lordManager.lords;

        if (instruments.Count == 0 && musicSources.Count == 0 && lords.Count == 0)
        {
            musicOverridenFadeRef!(__instance) = 1f;
            CompatManager.RecordSkip(FeatureId.FastSoundEngine);
            return false;
        }

        int ticksGame = Find.TickManager.TicksGame;
        Camera camera = Find.Camera;
        Vector3 camPos = camera.transform.position;
        if (ReferenceEquals(currentMap, cachedMusicMap)
            && ticksGame == cachedMusicTick
            && (camPos - cachedMusicCamPos).sqrMagnitude < 0.0001f)
        {
            musicOverridenFadeRef!(__instance) = cachedMusicFadeFactor;
            CompatManager.RecordSkip(FeatureId.FastSoundEngine);
            return false;
        }

        float minFactor = 1f;
        for (int i = 0; i < instruments.Count; i++)
        {
            var inst = (Building_MusicalInstrument)instruments[i];
            if (inst.IsBeingPlayed)
            {
                float f = getFadeFactorFn!(__instance, inst.Position.ToVector3Shifted(), inst.SoundRange, camera);
                if (f < minFactor) minFactor = f;
            }
        }

        for (int j = 0; j < musicSources.Count; j++)
        {
            Thing t = musicSources[j];
            CompPlaysMusic? comp = t.TryGetComp<CompPlaysMusic>();
            if (comp != null && comp.Playing)
            {
                float f = getFadeFactorFn!(__instance, t.Position.ToVector3Shifted(), comp.SoundRange, camera);
                if (f < minFactor) minFactor = f;
            }
        }

        for (int k = 0; k < lords.Count; k++)
        {
            if (lords[k].LordJob is LordJob_Ritual { AmbiencePlaying: not null } ritual &&
                !ritual.AmbiencePlaying.def.subSounds.NullOrEmpty())
            {
                float f = getFadeFactorFn!(__instance, ritual.selectedTarget.CenterVector3, ritual.AmbiencePlaying.def.subSounds[0].distRange, camera);
                if (f < minFactor) minFactor = f;
            }
        }

        cachedMusicMap = currentMap;
        cachedMusicTick = ticksGame;
        cachedMusicCamPos = camPos;
        cachedMusicFadeFactor = minFactor;
        musicOverridenFadeRef!(__instance) = minFactor;
        CompatManager.RecordHit(FeatureId.FastSoundEngine);
        return false;
    }
}
