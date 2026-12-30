using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace UnleashedOptimizer.Core;

/// <summary>
/// Optional reflection bridge to WPP's WppPawnTickResume so UnleashedOptimizer's
/// active-only HealthTick / HealthTickInterval fast paths preserve WPP's exact
/// per-hediff / per-stage resume tracking and Rand replay when WPP parallel pawn
/// ticking runs on worker threads and bails out to the main thread.
/// Zero overhead (single null check) when WPP is not installed.
/// </summary>
internal static class WppResumeBridge
{
    private static AccessTools.FieldRef<bool>? attachedRef;
    private static AccessTools.FieldRef<Pawn?>? rPawnRef;
    private static AccessTools.FieldRef<Action<ImmunityHandler, int>?>? immTickRef;

    private static Action<Hediff>? hTickFn;
    private static Action<Hediff>? hPostTickFn;
    private static Action<Hediff, int>? hTickIntFn;
    private static Action<Hediff, int>? hPostTickIntFn;
    private static Func<Hediff, bool>? removePassFn;
    private static Action<ImmunityHandler, int>? immunityFn;
    private static Action<Hediff, float>? heal1Fn;
    private static Action<Hediff, float>? heal2Fn;
    private static Func<HediffSet, bool>? hasRegenFn;
    private static Action<HediffGiver, Pawn, Hediff?>? giverFn;

    private static bool hookedAudit;

    public static void EnsureInitialized()
    {
        if (!hookedAudit)
        {
            hookedAudit = true;
            CompatManager.OnAuditCompleted += Refresh;
        }
        Refresh();
    }

    public static void Refresh()
    {
        try
        {
            Type? t = AccessTools.TypeByName("WPP.WppPawnTickResume");
            if (t == null)
            {
                attachedRef = null;
                rPawnRef = null;
                immTickRef = null;
                return;
            }

            FieldInfo? fAttached = AccessTools.Field(t, "Attached");
            FieldInfo? fRPawn = AccessTools.Field(t, "rPawn");
            FieldInfo? fImmTick = AccessTools.Field(t, "immTick");
            if (fAttached == null || fAttached.FieldType != typeof(bool))
            {
                attachedRef = null;
                return;
            }

            attachedRef = AccessTools.StaticFieldRefAccess<bool>(fAttached);
            rPawnRef = fRPawn != null && fRPawn.FieldType == typeof(Pawn)
                ? AccessTools.StaticFieldRefAccess<Pawn?>(fRPawn)
                : null;
            immTickRef = fImmTick != null && fImmTick.FieldType == typeof(Action<ImmunityHandler, int>)
                ? AccessTools.StaticFieldRefAccess<Action<ImmunityHandler, int>?>(fImmTick)
                : null;

            hTickFn = TryBind<Action<Hediff>>(t, "HTick", new[] { typeof(Hediff) });
            hPostTickFn = TryBind<Action<Hediff>>(t, "HPostTick", new[] { typeof(Hediff) });
            hTickIntFn = TryBind<Action<Hediff, int>>(t, "HTickInt", new[] { typeof(Hediff), typeof(int) });
            hPostTickIntFn = TryBind<Action<Hediff, int>>(t, "HPostTickInt", new[] { typeof(Hediff), typeof(int) });
            removePassFn = TryBind<Func<Hediff, bool>>(t, "RemovePass", new[] { typeof(Hediff) });
            immunityFn = TryBind<Action<ImmunityHandler, int>>(t, "Immunity", new[] { typeof(ImmunityHandler), typeof(int) });
            heal1Fn = TryBind<Action<Hediff, float>>(t, "Heal1", new[] { typeof(Hediff), typeof(float) });
            heal2Fn = TryBind<Action<Hediff, float>>(t, "Heal2", new[] { typeof(Hediff), typeof(float) });
            hasRegenFn = TryBind<Func<HediffSet, bool>>(t, "HasRegen", new[] { typeof(HediffSet) });
            giverFn = TryBind<Action<HediffGiver, Pawn, Hediff?>>(t, "Giver", new[] { typeof(HediffGiver), typeof(Pawn), typeof(Hediff) });
        }
        catch
        {
            attachedRef = null;
            rPawnRef = null;
            immTickRef = null;
        }
    }

    private static T? TryBind<T>(Type owner, string name, Type[] args) where T : Delegate
    {
        MethodInfo? m = AccessTools.Method(owner, name, args);
        return m != null ? (T)m.CreateDelegate(typeof(T)) : null;
    }

    public static bool IsActive
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => attachedRef != null && attachedRef();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsResumingPawn(Pawn pawn)
    {
        return rPawnRef != null && ReferenceEquals(rPawnRef(), pawn);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HTick(Hediff h)
    {
        if (IsActive && hTickFn != null)
        {
            hTickFn(h);
        }
        else
        {
            h.Tick();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HPostTick(Hediff h)
    {
        if (IsActive && hPostTickFn != null)
        {
            hPostTickFn(h);
        }
        else
        {
            h.PostTick();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HTickInt(Hediff h, int delta)
    {
        if (IsActive && hTickIntFn != null)
        {
            hTickIntFn(h, delta);
        }
        else
        {
            h.TickInterval(delta);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void HPostTickInt(Hediff h, int delta)
    {
        if (IsActive && hPostTickIntFn != null)
        {
            hPostTickIntFn(h, delta);
        }
        else
        {
            h.PostTickInterval(delta);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CheckShouldRemove(Hediff h)
    {
        return IsActive && removePassFn != null ? removePassFn(h) : h.ShouldRemove;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Immunity(ImmunityHandler im, int delta, Action<ImmunityHandler, int> fallback)
    {
        if (IsActive && immunityFn != null && immTickRef != null && immTickRef() != null)
        {
            immunityFn(im, delta);
        }
        else
        {
            fallback(im, delta);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Heal1(Hediff h, float amount)
    {
        if (IsActive && heal1Fn != null)
        {
            heal1Fn(h, amount);
        }
        else
        {
            h.Heal(amount);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Heal2(Hediff h, float amount)
    {
        if (IsActive && heal2Fn != null)
        {
            heal2Fn(h, amount);
        }
        else
        {
            h.Heal(amount);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasRegen(HediffSet hs)
    {
        return IsActive && hasRegenFn != null ? hasRegenFn(hs) : hs.HasRegeneration;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Giver(HediffGiver g, Pawn p, Hediff? cause)
    {
        if (IsActive && giverFn != null)
        {
            giverFn(g, p, cause);
        }
        else
        {
            g.OnIntervalPassed(p, cause);
        }
    }
}
