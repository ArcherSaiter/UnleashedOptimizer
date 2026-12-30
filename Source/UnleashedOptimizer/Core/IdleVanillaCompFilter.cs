using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace UnleashedOptimizer.Core;

/// <summary>
/// Shared, lossless fast-skip filter for high-frequency idle vanilla ThingComp.CompTick() calls.
/// Invoked inline by FusedPawnTickOpt and FastPassiveThingCompsOpt (and standalone prefixes where appropriate)
/// so idle comps skip virtual dispatch and profiler overhead when their vanilla CompTick() is a guaranteed no-op.
/// Every covered comp type checks exact runtime type and Harmony foreign-patch status before skipping.
/// </summary>
internal static class IdleVanillaCompFilter
{
    private sealed class OverseerSnap
    {
        public int LastCheckTick = -1;
        public Pawn? Overseer;
        public int ControlledCount = -1;
        public bool IsOverseen;
    }

    private static readonly ConditionalWeakTable<CompOverseerSubject, OverseerSnap> OverseerSnaps = new();

    private static AccessTools.FieldRef<CompAttachBase, List<AttachableThing>?>? attachListRef;
    private static AccessTools.FieldRef<StunHandler, int>? stunTicksLeftRef;
    private static AccessTools.FieldRef<StunHandler, Effecter?>? stunEmpEffecterRef;
    private static AccessTools.FieldRef<StunHandler, Dictionary<DamageDef, int>?>? stunAdaptDictRef;
    private static AccessTools.FieldRef<StunHandler, bool>? stunDisableRotRef;
    private static AccessTools.FieldRef<CompOverseerSubject, Effecter?>? overseerEffectRef;
    private static AccessTools.FieldRef<CompCanBeDormant, int>? dormantWakeTickRef;
    private static AccessTools.FieldRef<CompMechanoid, bool>? mechActiveRef;
    private static AccessTools.FieldRef<CompMechanoid, bool>? mechDeactivatedRef;
    private static AccessTools.FieldRef<CompFireBurst, Effecter?>? fireBurstEffecterRef;
    private static AccessTools.FieldRef<CompFireBurst, CompExplosive?>? fireBurstExplosiveRef;
    private static AccessTools.FieldRef<CompThrownFleckEmitter, bool>? fleckEmittedRef;

    private static MethodInfo? mHoldingTick;
    private static MethodInfo? mAttachTick;
    private static MethodInfo? mStunnableTick;
    private static MethodInfo? mStunHandlerTick;
    private static MethodInfo? mEggLayerTick;
    private static MethodInfo? mOverseerTick;
    private static MethodInfo? mCanBeDormantTick;
    private static MethodInfo? mMechanoidTick;
    private static MethodInfo? mFireBurstTick;
    private static MethodInfo? mFleckEmitterTick;

    private static volatile bool foreignHolding;
    private static volatile bool foreignAttach;
    private static volatile bool foreignStunnable;
    private static volatile bool foreignEggLayer;
    private static volatile bool foreignOverseer;
    private static volatile bool foreignCanBeDormant;
    private static volatile bool foreignMechanoid;
    private static volatile bool foreignFireBurst;
    private static volatile bool foreignFleckEmitter;

    private static bool initialized;
    private static readonly object InitLock = new();

    public static void EnsureInitialized(Harmony? harmony = null)
    {
        if (initialized)
        {
            return;
        }

        lock (InitLock)
        {
            if (initialized)
            {
                return;
            }

            attachListRef = ReflectionUtil.TryFieldRef<CompAttachBase, List<AttachableThing>?>("attachments");
            stunTicksLeftRef = ReflectionUtil.TryFieldRef<StunHandler, int>("stunTicksLeft");
            stunEmpEffecterRef = ReflectionUtil.TryFieldRef<StunHandler, Effecter?>("empEffecter");
            stunAdaptDictRef = ReflectionUtil.TryFieldRef<StunHandler, Dictionary<DamageDef, int>?>("adaptationTicksLeft");
            stunDisableRotRef = ReflectionUtil.TryFieldRef<StunHandler, bool>("disableRotation");
            overseerEffectRef = ReflectionUtil.TryFieldRef<CompOverseerSubject, Effecter?>("effect");
            dormantWakeTickRef = ReflectionUtil.TryFieldRef<CompCanBeDormant, int>("wakeUpOnTick");
            mechActiveRef = ReflectionUtil.TryFieldRef<CompMechanoid, bool>("active");
            mechDeactivatedRef = ReflectionUtil.TryFieldRef<CompMechanoid, bool>("deactivated");
            fireBurstEffecterRef = ReflectionUtil.TryFieldRef<CompFireBurst, Effecter?>("effecter");
            fireBurstExplosiveRef = ReflectionUtil.TryFieldRef<CompFireBurst, CompExplosive?>("compExplosive");
            fleckEmittedRef = ReflectionUtil.TryFieldRef<CompThrownFleckEmitter, bool>("emittedBefore");

            mHoldingTick = AccessTools.DeclaredMethod(typeof(CompHoldingPlatformTarget), nameof(ThingComp.CompTick), Type.EmptyTypes);
            mAttachTick = AccessTools.DeclaredMethod(typeof(CompAttachBase), nameof(ThingComp.CompTick), Type.EmptyTypes);
            mStunnableTick = AccessTools.DeclaredMethod(typeof(CompStunnable), nameof(ThingComp.CompTick), Type.EmptyTypes);
            mStunHandlerTick = AccessTools.DeclaredMethod(typeof(StunHandler), nameof(StunHandler.StunHandlerTick), Type.EmptyTypes);
            mEggLayerTick = AccessTools.DeclaredMethod(typeof(CompEggLayer), nameof(ThingComp.CompTick), Type.EmptyTypes);
            mOverseerTick = AccessTools.DeclaredMethod(typeof(CompOverseerSubject), nameof(ThingComp.CompTick), Type.EmptyTypes);
            mCanBeDormantTick = AccessTools.DeclaredMethod(typeof(CompCanBeDormant), nameof(ThingComp.CompTick), Type.EmptyTypes);
            mMechanoidTick = AccessTools.DeclaredMethod(typeof(CompMechanoid), nameof(ThingComp.CompTick), Type.EmptyTypes);
            mFireBurstTick = AccessTools.DeclaredMethod(typeof(CompFireBurst), nameof(ThingComp.CompTick), Type.EmptyTypes);
            mFleckEmitterTick = AccessTools.DeclaredMethod(typeof(CompThrownFleckEmitter), nameof(ThingComp.CompTick), Type.EmptyTypes);

            if (harmony != null)
            {
                MethodInfo? mDisc = AccessTools.DeclaredMethod(typeof(CompOverseerSubject), nameof(CompOverseerSubject.Notify_DisconnectedFromOverseer));
                if (mDisc != null)
                {
                    harmony.Patch(mDisc, postfix: new HarmonyMethod(typeof(IdleVanillaCompFilter), nameof(OnOverseerDisconnected)));
                }
            }

            RefreshForeignFlags();
            CompatManager.OnAuditCompleted += RefreshForeignFlags;
            GameLifecycleHooks.OnSessionReset += () => OverseerSnaps.Clear();
            initialized = true;
        }
    }

    private static void OnOverseerDisconnected(CompOverseerSubject __instance)
    {
        if (__instance != null && OverseerSnaps.TryGetValue(__instance, out OverseerSnap? snap))
        {
            snap.IsOverseen = false;
            snap.LastCheckTick = -1;
        }
    }

    public static void RefreshForeignFlags()
    {
        foreignHolding = ReflectionUtil.HasForeignPatch(mHoldingTick);
        foreignAttach = ReflectionUtil.HasForeignPatch(mAttachTick);
        foreignStunnable = ReflectionUtil.HasForeignPatch(mStunnableTick) || ReflectionUtil.HasForeignPatch(mStunHandlerTick);
        foreignEggLayer = ReflectionUtil.HasForeignPatch(mEggLayerTick);
        foreignOverseer = ReflectionUtil.HasForeignPatch(mOverseerTick);
        foreignCanBeDormant = ReflectionUtil.HasForeignPatch(mCanBeDormantTick);
        foreignMechanoid = ReflectionUtil.HasForeignPatch(mMechanoidTick) || foreignCanBeDormant;
        foreignFireBurst = ReflectionUtil.HasForeignPatch(mFireBurstTick);
        foreignFleckEmitter = ReflectionUtil.HasForeignPatch(mFleckEmitterTick);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CanSkipHoldingPlatformTarget(CompHoldingPlatformTarget ht)
    {
        if (foreignHolding || ht.GetType() != typeof(CompHoldingPlatformTarget))
        {
            return false;
        }

        ThingWithComps? parent = ht.parent;
        if (parent == null)
        {
            return false;
        }

        if (parent is Pawn pawn)
        {
            if (!pawn.SpawnedOrAnyParentSpawned)
            {
                return true;
            }

            if (pawn.ParentHolder is not Building_HoldingPlatform
                && ht.targetHolder == null
                && !ht.isEscaping
                && (pawn.Faction == Faction.OfPlayer
                    || !TutorSystem.AdaptiveTrainingEnabled
                    || (ConceptDefOf.CapturingEntities != null && PlayerKnowledgeDatabase.IsComplete(ConceptDefOf.CapturingEntities))))
            {
                return true;
            }

            return false;
        }

        return parent.ParentHolder is not Building_HoldingPlatform
            && (!TutorSystem.AdaptiveTrainingEnabled
                || (ConceptDefOf.CapturingEntities != null && PlayerKnowledgeDatabase.IsComplete(ConceptDefOf.CapturingEntities)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CanSkipOverseerSubject(CompOverseerSubject os)
    {
        if (foreignOverseer || overseerEffectRef == null || os.GetType() != typeof(CompOverseerSubject))
        {
            return false;
        }

        if (overseerEffectRef(os) != null)
        {
            return false;
        }

        if (os.parent is not Pawn pawn)
        {
            return false;
        }

        if (!pawn.Spawned || !pawn.Awake() || pawn.Faction != Faction.OfPlayer)
        {
            return true;
        }

        int now = GenTicks.TicksGame;
        OverseerSnap snap = OverseerSnaps.GetOrCreateValue(os);
        if (snap.IsOverseen
            && (uint)(now - snap.LastCheckTick) < 15u
            && snap.Overseer is { Dead: false, Destroyed: false, mechanitor: { } mech }
            && mech.ControlledPawns != null
            && mech.ControlledPawns.Count == snap.ControlledCount)
        {
            return true;
        }

        if (!pawn.IsColonyMechRequiringMechanitor())
        {
            Pawn? overseer = pawn.GetOverseer();
            snap.Overseer = overseer;
            snap.ControlledCount = overseer?.mechanitor?.ControlledPawns?.Count ?? -1;
            snap.LastCheckTick = now;
            snap.IsOverseen = overseer != null;
            return true;
        }

        snap.IsOverseen = false;
        snap.LastCheckTick = now;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldSkipCompTick(ThingComp c)
    {
        if (!initialized)
        {
            return false;
        }

        switch (c)
        {
            case CompHoldingPlatformTarget ht:
                return CanSkipHoldingPlatformTarget(ht);

            case CompAttachBase ab:
                if (foreignAttach || attachListRef == null || ab.GetType() != typeof(CompAttachBase))
                {
                    return false;
                }
                List<AttachableThing>? atts = attachListRef(ab);
                return atts == null || atts.Count == 0;

            case CompEggLayer el:
                return !foreignEggLayer
                    && el.GetType() == typeof(CompEggLayer)
                    && el.parent != null
                    && !el.parent.IsHashIntervalTick(2500);

            case CompStunnable st:
                if (foreignStunnable
                    || stunTicksLeftRef == null
                    || stunEmpEffecterRef == null
                    || stunDisableRotRef == null
                    || stunAdaptDictRef == null
                    || st.GetType() != typeof(CompStunnable))
                {
                    return false;
                }
                StunHandler? sh = st.StunHandler;
                if (sh == null)
                {
                    return false;
                }
                Dictionary<DamageDef, int>? adapt = stunAdaptDictRef(sh);
                return stunTicksLeftRef(sh) <= 0
                    && stunEmpEffecterRef(sh) == null
                    && !stunDisableRotRef(sh)
                    && (adapt == null || adapt.Count == 0);

            case CompOverseerSubject os:
                return CanSkipOverseerSubject(os);

            case CompMechanoid cm:
                if (foreignMechanoid
                    || dormantWakeTickRef == null
                    || mechActiveRef == null
                    || mechDeactivatedRef == null
                    || cm.GetType() != typeof(CompMechanoid)
                    || cm.parent == null)
                {
                    return false;
                }
                if (dormantWakeTickRef(cm) != int.MinValue || cm.parent.IsHashIntervalTick(250))
                {
                    return false;
                }
                return !mechActiveRef(cm)
                    || (!mechDeactivatedRef(cm) && Faction.OfMechanoids?.deactivated != true);

            case CompCanBeDormant cbd:
                return !foreignCanBeDormant
                    && dormantWakeTickRef != null
                    && cbd.GetType() == typeof(CompCanBeDormant)
                    && cbd.parent != null
                    && dormantWakeTickRef(cbd) == int.MinValue
                    && !cbd.parent.IsHashIntervalTick(250);

            case CompFireBurst fb:
                if (foreignFireBurst
                    || fireBurstEffecterRef == null
                    || fireBurstExplosiveRef == null
                    || fb.GetType() != typeof(CompFireBurst))
                {
                    return false;
                }
                CompExplosive? exp = fireBurstExplosiveRef(fb);
                return fireBurstEffecterRef(fb) == null && exp != null && !exp.wickStarted;

            case CompThrownFleckEmitter tfe:
                if (foreignFleckEmitter || fleckEmittedRef == null || tfe.GetType() != typeof(CompThrownFleckEmitter))
                {
                    return false;
                }
                ThingWithComps? tp = tfe.parent;
                if (tp == null || !tp.Spawned)
                {
                    return true;
                }
                if (tfe.props is CompProperties_ThrownFleckEmitter feProps && feProps.emissionInterval == -1 && fleckEmittedRef(tfe))
                {
                    return true;
                }
                return tp is Building_MusicalInstrument { IsBeingPlayed: false };

            default:
                return false;
        }
    }
}
