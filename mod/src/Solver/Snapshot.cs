using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Godot;
using MegaCrit.Sts2.Core.Models;

namespace DeepSpire.Solver;

/// Save/restore: starting from a few root objects, find every reachable object that can change;
/// Save() keeps a copy of each, Restore() writes the copy's content back into the same object.
/// The objects themselves are not replaced (addresses stay), so every reference to them in the game stays valid.
/// Screen nodes (Godot objects) are neither saved nor walked into.
public static class Snapshot
{
    private sealed class Raw { public byte Data; }

    internal sealed class TypeInfo
    {
        public Type T = null!;
        // 0 skip, 1 plain object, 2 delegate (walked, not saved), 3 reference array, 4 struct array containing references, 5 array without references, 6 game model (only if mutable)
        public int Mode;
        public int BaseSize;          // total size of a non-array object (including the 16-byte object header)
        public int ElemSize;          // array element size
        public bool Finalizable;
        public bool IsArray;
        public int[] Refs = Array.Empty<int>();          // offset of each reference field
        public FieldInfo[][] Paths = Array.Empty<FieldInfo[]>();  // one per entry of Refs, used to verify the offsets by reflection
        public int[]? Sorted;
        public int Validated;
    }

    public sealed class Snap
    {
        internal object[] Obj = null!;
        internal object[] Copy = null!;
        internal TypeInfo[] Ti = null!;
        public int Count;
        public long Bytes;

        /// Estimated memory this snapshot holds: the copies (content + 16 bytes of object header each) and the three arrays.
        public long Footprint => Bytes + 16L * Count + 24L * Obj.Length + 120;
    }

    private static readonly Dictionary<Type, TypeInfo> Infos = new();
    private static readonly Func<object, object> Clone = (Func<object, object>)typeof(object)
        .GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)!
        .CreateDelegate(typeof(Func<object, object>));

    public static readonly List<object> Roots = new();
    public static int LayoutMismatches;      // offset verification failures; must be 0
    public static int LayoutChecked;
    public static int UnsupportedArrays;
    public static int MaxObjects = 400_000;  // give up when more objects than this are reached (the walk went somewhere it should not)
    public static readonly List<string> LayoutErrors = new();

    // types that are not combat rules and must not be touched by a snapshot (by full type name prefix)
    private static readonly string[] Prune =
    {
        "MegaCrit.Sts2.Core.Map.", "MegaCrit.Sts2.Core.Logging", "MegaCrit.Sts2.Core.Localization.LocT",
        "MegaCrit.Sts2.Core.Nodes", "MegaCrit.Sts2.Core.Saves", "MegaCrit.Sts2.Core.Platform", "MegaCrit.Sts2.Core.Audio",
        "MegaCrit.Sts2.Core.Assets", "MegaCrit.Sts2.Core.Modding", "DeepSpire.",
        "System.Text.Json", "System.Reflection", "System.Text.RegularExpressions", "System.Globalization",
        "System.WeakReference", "System.Runtime.CompilerServices.ConditionalWeakTable", "System.Threading.ExecutionContext",
        "System.Threading.Timer", "System.Collections.Generic.GenericEqualityComparer", "System.Net", "System.IO",
        "System.Diagnostics", "System.Runtime.InteropServices", "Microsoft.", "HarmonyLib", "MonoMod", "Godot.", "Sentry", "Steamworks",
        // the game's own fight recording and the full-state copies kept for its checksums: bookkeeping, not rules.
        // Both are switched off during a search (Board.EnterBlind), so nothing in them changes.
        "MegaCrit.Sts2.Core.Multiplayer.Replay.", "MegaCrit.Sts2.Core.Entities.Multiplayer.NetFullCombatState",
    };

    public static bool IsGodotType(Type t) => typeof(GodotObject).IsAssignableFrom(t);

    private static bool Skip(Type t)
    {
        if (t == typeof(string) || t.IsPointer) return true;
        if (IsGodotType(t)) return true;
        if (typeof(MemberInfo).IsAssignableFrom(t) || typeof(Assembly).IsAssignableFrom(t) || typeof(Module).IsAssignableFrom(t)) return true;
        if (typeof(System.Threading.Thread).IsAssignableFrom(t) || typeof(System.Threading.SynchronizationContext).IsAssignableFrom(t)) return true;
        if (typeof(System.IO.Stream).IsAssignableFrom(t) || typeof(System.IO.TextWriter).IsAssignableFrom(t)) return true;
        if (typeof(SafeHandle).IsAssignableFrom(t)) return true;
        if (t == typeof(ProbeA) || t == typeof(ProbeB) || t == typeof(ProbeS)) return false;   // small classes for the self-test
        Type e = t.IsArray ? t.GetElementType()! : t;                                          // List<Choice> keeps its items in a Choice[]
        if (e == typeof(BoardState) || e == typeof(Choice)) return false;                      // the board's own state must be saved along
        string n = t.FullName ?? t.Name;
        foreach (string p in Prune) if (n.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    // ---------- object memory layout (read from .NET runtime internals, so every type is verified again by reflection) ----------

    private static int OffsetOf(FieldInfo f) => (int)((uint)Marshal.ReadInt32(f.FieldHandle.Value + 12) & 0x7FFFFFF);

    private static void Collect(Type t, int at, List<int> refs, List<FieldInfo[]> paths, List<FieldInfo> prefix)
    {
        for (Type? c = t; c != null && c != typeof(object) && c != typeof(ValueType); c = c.BaseType)
        {
            if (c.GetCustomAttribute<InlineArrayAttribute>() != null) throw new NotSupportedException("inline array " + c);
            foreach (FieldInfo f in c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                Type ft = f.FieldType;
                if (ft.IsPointer || ft.IsPrimitive || ft.IsEnum || ft.IsFunctionPointer || ft.IsByRef || ft.IsByRefLike) continue;
                int o = at + OffsetOf(f);
                prefix.Add(f);
                if (!ft.IsValueType) { refs.Add(o); paths.Add(prefix.ToArray()); }
                else Collect(ft, o, refs, paths, prefix);
                prefix.RemoveAt(prefix.Count - 1);
            }
        }
    }

    private static readonly Type?[] CacheT = new Type?[4096];
    private static readonly TypeInfo?[] CacheI = new TypeInfo?[4096];

    private static TypeInfo Info(Type t)
    {
        int h = (int)(t.TypeHandle.Value >> 4) & 4095;
        if (ReferenceEquals(CacheT[h], t)) return CacheI[h]!;
        if (!Infos.TryGetValue(t, out TypeInfo? i)) { i = Build(t); Infos[t] = i; }
        CacheT[h] = t; CacheI[h] = i;
        return i;
    }

    private static TypeInfo Build(Type t)
    {
        TypeInfo i = new TypeInfo { T = t, IsArray = t.IsArray };
        IntPtr mt = t.TypeHandle.Value;
        i.BaseSize = Marshal.ReadInt32(mt + 4);
        List<int> refs = new(); List<FieldInfo[]> paths = new();
        try
        {
            if (Skip(t)) i.Mode = 0;
            else if (t.IsArray)
            {
                if (!t.IsSZArray) { i.Mode = 0; UnsupportedArrays++; }
                else
                {
                    i.ElemSize = (ushort)Marshal.ReadInt16(mt);
                    Type e = t.GetElementType()!;
                    if (e.IsPointer) i.Mode = 5;
                    else if (!e.IsValueType) i.Mode = Skip(e) && e.IsSealed ? 5 : 3;
                    else { if (!e.IsPrimitive && !e.IsEnum) Collect(e, 0, refs, paths, new List<FieldInfo>()); i.Mode = refs.Count > 0 ? 4 : 5; }
                }
            }
            else
            {
                Collect(t, 0, refs, paths, new List<FieldInfo>());
                i.Mode = typeof(Delegate).IsAssignableFrom(t) ? 2 : typeof(AbstractModel).IsAssignableFrom(t) ? 6 : 1;
            }
        }
        catch (Exception e)
        {
            i.Mode = 0; refs.Clear(); paths.Clear();
            if (LayoutErrors.Count < 20) LayoutErrors.Add("build " + t + ": " + e.Message);
            LayoutMismatches++;
        }
        i.Refs = refs.ToArray(); i.Paths = paths.ToArray();
        i.Finalizable = i.Mode != 0 && t.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes)?.DeclaringType != typeof(object);
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte Data(object o) => ref Unsafe.As<Raw>(o).Data;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref object? RefAt(ref byte d, nint offset) => ref Unsafe.As<byte, object?>(ref Unsafe.Add(ref d, offset));

    private const int ArrayData = 8;   // arrays: after the object header come 8 bytes of length, then the elements

    private static nuint Size(object o, TypeInfo i) =>
        i.IsArray ? (nuint)(ArrayData + (long)i.ElemSize * ((Array)o).Length) : (nuint)(i.BaseSize - 16);

    /// Reads every reference field of this object by reflection and compares with what the offsets give. Done only on the first few objects of each type.
    private static void Validate(object o, TypeInfo i)
    {
        i.Validated++;
        try
        {
            ref byte d = ref Data(o);
            if (i.Mode is 1 or 2 or 6)
            {
                for (int k = 0; k < i.Refs.Length; k++)
                {
                    if (!Follow(o, i.Paths[k], out object? expect)) continue;
                    LayoutChecked++;
                    if (!ReferenceEquals(expect, RefAt(ref d, i.Refs[k]))) Mismatch(i, k);
                }
                if (i.Refs.Length > 0 && i.Refs.Max() + 8 > i.BaseSize - 16) Mismatch(i, -1);
            }
            else if (i.Mode is 3 or 4 or 5)
            {
                Array a = (Array)o;
                nint dataOff = Unsafe.ByteOffset(ref d, ref MemoryMarshal.GetArrayDataReference(a));
                LayoutChecked++;
                if (dataOff != ArrayData) Mismatch(i, -2);
                if (a.Length == 0) return;
                if (i.Mode == 3)
                {
                    if (i.ElemSize != 8) Mismatch(i, -3);
                    foreach (int j in new[] { 0, a.Length - 1 })
                    {
                        LayoutChecked++;
                        if (!ReferenceEquals(a.GetValue(j), RefAt(ref d, ArrayData + (nint)j * 8))) Mismatch(i, -4);
                    }
                }
                else if (i.Mode == 4)
                {
                    int j = a.Length - 1;
                    object elem = a.GetValue(j)!;
                    for (int k = 0; k < i.Refs.Length; k++)
                    {
                        if (!Follow(elem, i.Paths[k], out object? expect)) continue;
                        LayoutChecked++;
                        if (!ReferenceEquals(expect, RefAt(ref d, ArrayData + (nint)j * i.ElemSize + i.Refs[k]))) Mismatch(i, k);
                    }
                }
            }
        }
        catch (Exception e)
        {
            if (LayoutErrors.Count < 20) LayoutErrors.Add("validate " + i.T + ": " + e.GetType().Name + " " + e.Message);
        }
    }

    private static bool Follow(object start, FieldInfo[] path, out object? result)
    {
        object? cur = start; result = null;
        foreach (FieldInfo f in path)
        {
            if (cur == null) return false;                          // e.g. an empty Nullable<T>
            if (!f.DeclaringType!.IsInstanceOfType(cur)) return false;   // e.g. a boxed Nullable<T>
            cur = f.GetValue(cur);
        }
        result = cur;
        return true;
    }

    private static void Mismatch(TypeInfo i, int k)
    {
        LayoutMismatches++;
        if (LayoutErrors.Count < 20) LayoutErrors.Add("mismatch " + i.T + " #" + k);
    }

    // ---------- walk ----------

    private static object?[] _slots = new object?[1 << 17];
    private static int[] _stamp = new int[1 << 17];
    private static int _gen;
    private static object[] _queue = new object[1 << 16];
    private static int _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Push(object? o)
    {
        if (o == null) return;
        if (_count == _queue.Length)   // grow before inserting, so the hash table is at most half full
        {
            if (_count >= MaxObjects) throw new InvalidOperationException("object graph too large: more than " + MaxObjects + " objects");
            if (_count * 4 > _slots.Length) Grow();
            Array.Resize(ref _queue, _count * 2);
        }
        int mask = _slots.Length - 1;
        int h = (RuntimeHelpers.GetHashCode(o) * -1640531527 >>> 8) & mask;
        while (_stamp[h] == _gen)
        {
            if (ReferenceEquals(_slots[h], o)) return;
            h = (h + 1) & mask;
        }
        _stamp[h] = _gen; _slots[h] = o;
        _queue[_count++] = o;
    }

    private static void Grow()
    {
        if (_slots.Length >= 1 << 24) throw new InvalidOperationException("object graph too large: " + _count);
        _slots = new object?[_slots.Length * 4]; _stamp = new int[_slots.Length]; _gen = 1;
        int mask = _slots.Length - 1;
        for (int k = 0; k < _count; k++)
        {
            object o = _queue[k];
            int h = (RuntimeHelpers.GetHashCode(o) * -1640531527 >>> 8) & mask;
            while (_stamp[h] == _gen) h = (h + 1) & mask;
            _stamp[h] = _gen; _slots[h] = o;
        }
    }

    /// Walks every reachable object; the result is in _queue[0.._count). With a non-null parent it records who points at whom.
    private static int Walk(int[]? parent = null)
    {
        _gen++; _count = 0;
        foreach (object r in Roots) Push(r);
        for (int k = 0; k < _count; k++)
        {
            object o = _queue[k];
            TypeInfo i = Info(o.GetType());
            if (i.Validated < 2 && i.Mode != 0) Validate(o, i);
            int before = _count;
            switch (i.Mode)
            {
                case 0: case 5: break;
                case 6:
                    if (!Unsafe.As<AbstractModel>(o).IsMutable) break;
                    goto case 1;
                case 1: case 2:
                {
                    ref byte d = ref Data(o);
                    foreach (int r in i.Refs) Push(RefAt(ref d, r));
                    break;
                }
                case 3:
                {
                    int len = ((Array)o).Length; ref byte d = ref Unsafe.Add(ref Data(o), ArrayData);
                    for (int j = 0; j < len; j++) Push(RefAt(ref d, (nint)j * 8));
                    break;
                }
                case 4:
                {
                    int len = ((Array)o).Length; ref byte d = ref Unsafe.Add(ref Data(o), ArrayData);
                    for (int j = 0; j < len; j++)
                    {
                        ref byte e = ref Unsafe.Add(ref d, (nint)j * i.ElemSize);
                        foreach (int r in i.Refs) Push(RefAt(ref e, r));
                    }
                    break;
                }
            }
            if (parent != null)
            {
                if (parent.Length < _count) throw new InvalidOperationException("parent array too small");
                for (int z = before; z < _count; z++) parent[z] = k;
            }
        }
        return _count;
    }

    private static bool Saved(object o, TypeInfo i) => i.Mode is 1 or 3 or 4 or 5 || (i.Mode == 6 && Unsafe.As<AbstractModel>(o).IsMutable);

    // ---------- save / restore ----------

    public static Snap Save()
    {
        int n = Walk();
        // collected in buffers that are reused, then copied into arrays of exactly the needed length:
        // not every walked object is saved, and a tree keeps very many snapshots
        if (_saveObj.Length < n)
        {
            _saveObj = new object[n + n / 2]; _saveCopy = new object[n + n / 2]; _saveTi = new TypeInfo[n + n / 2];
        }
        Snap s = new Snap();
        int m = 0;
        for (int k = 0; k < n; k++)
        {
            object o = _queue[k]; TypeInfo i = Info(o.GetType());
            if (!Saved(o, i)) continue;
            s.Bytes += (long)Size(o, i);
            object c = Clone(o);
            if (i.Finalizable) GC.SuppressFinalize(c);
            _saveObj[m] = o; _saveTi[m] = i; _saveCopy[m++] = c;
        }
        s.Obj = _saveObj.AsSpan(0, m).ToArray();
        s.Copy = _saveCopy.AsSpan(0, m).ToArray();
        s.Ti = _saveTi.AsSpan(0, m).ToArray();
        Array.Clear(_saveCopy, 0, m);   // the buffer must not keep the copies of a dropped snapshot alive
        s.Count = m;
        return s;
    }

    private static object[] _saveObj = Array.Empty<object>(), _saveCopy = Array.Empty<object>();
    private static TypeInfo[] _saveTi = Array.Empty<TypeInfo>();

    private static bool Same(object o, object c, TypeInfo i)
    {
        if (i.IsArray && ((Array)o).Length != ((Array)c).Length) return false;
        int z = (int)Size(o, i);
        return MemoryMarshal.CreateReadOnlySpan(ref Data(o), z).SequenceEqual(MemoryMarshal.CreateReadOnlySpan(ref Data(c), z));
    }

    private static void CopyFields(object from, object to, TypeInfo i)
    {
        int z = i.BaseSize - 16;
        ref byte d = ref Data(to); ref byte s = ref Data(from);
        int[] refs = i.Sorted ??= i.Refs.OrderBy(x => x).ToArray();
        int r = 0;
        for (int at = 0; at < z; at += 8)
        {
            if (r < refs.Length && refs[r] == at) { r++; RefAt(ref d, at) = RefAt(ref s, at); }
            else if (z - at >= 8) Unsafe.As<byte, long>(ref Unsafe.Add(ref d, at)) = Unsafe.As<byte, long>(ref Unsafe.Add(ref s, at));
            else for (int b = at; b < z; b++) Unsafe.Add(ref d, b) = Unsafe.Add(ref s, b);
        }
        if (r != refs.Length) throw new InvalidOperationException("bad layout " + i.T);
    }

    /// Writes the snapshot back. Only objects whose content changed are written; returns how many.
    public static int Restore(Snap s)
    {
        int changed = 0;
        for (int k = 0; k < s.Count; k++)
        {
            object o = s.Obj[k], c = s.Copy[k]; TypeInfo i = s.Ti[k];
            if (Same(o, c, i)) continue;
            if (i.IsArray) Array.Copy((Array)c, (Array)o, ((Array)c).Length);
            else CopyFields(c, o, i);
            changed++;
        }
        return changed;
    }

    /// No restore, only counting: how many objects differ from the snapshot, grouped by type.
    public static Dictionary<string, int> Diff(Snap s)
    {
        Dictionary<string, int> d = new();
        for (int k = 0; k < s.Count; k++)
        {
            if (Same(s.Obj[k], s.Copy[k], s.Ti[k])) continue;
            string n = s.Ti[k].T.ToString();
            d[n] = d.GetValueOrDefault(n) + 1;
        }
        return d;
    }

    // ---------- swapping one object for another ----------

    /// In every object a snapshot would save: each reference to `from` is changed to point at `to`.
    /// A reference is left alone (and counted in `skipped`) when its declared type cannot hold `to`.
    /// Returns how many references were changed. Restoring a snapshot taken before the call undoes it.
    public static int ReplaceReference(object from, object to, out int skipped)
    {
        int n = Walk(), changed = 0;
        skipped = 0;
        for (int k = 0; k < n; k++)
        {
            object o = _queue[k]; TypeInfo i = Info(o.GetType());
            if (!Saved(o, i)) continue;
            if (i.Mode is 1 or 6)
            {
                ref byte d = ref Data(o);
                for (int x = 0; x < i.Refs.Length; x++)
                {
                    ref object? slot = ref RefAt(ref d, i.Refs[x]);
                    if (!ReferenceEquals(slot, from)) continue;
                    if (i.Paths[x][^1].FieldType.IsInstanceOfType(to)) { slot = to; changed++; } else skipped++;
                }
            }
            else if (i.Mode == 3)
            {
                bool fits = i.T.GetElementType()!.IsInstanceOfType(to);
                int len = ((Array)o).Length; ref byte d = ref Unsafe.Add(ref Data(o), ArrayData);
                for (int j = 0; j < len; j++)
                {
                    ref object? slot = ref RefAt(ref d, (nint)j * 8);
                    if (!ReferenceEquals(slot, from)) continue;
                    if (fits) { slot = to; changed++; } else skipped++;
                }
            }
            else if (i.Mode == 4)
            {
                int len = ((Array)o).Length; ref byte d = ref Unsafe.Add(ref Data(o), ArrayData);
                for (int j = 0; j < len; j++)
                {
                    ref byte e = ref Unsafe.Add(ref d, (nint)j * i.ElemSize);
                    for (int x = 0; x < i.Refs.Length; x++)
                    {
                        ref object? slot = ref RefAt(ref e, i.Refs[x]);
                        if (!ReferenceEquals(slot, from)) continue;
                        if (i.Paths[x][^1].FieldType.IsInstanceOfType(to)) { slot = to; changed++; } else skipped++;
                    }
                }
            }
        }
        return changed;
    }

    // ---------- stripping the screen off the rules objects ----------

    private static readonly Dictionary<Delegate, Delegate?> FilterCache = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<MethodInfo, bool> MethodIsUi = new();

    private static bool IsUiDelegate(Delegate d)
    {
        if (d.Target is GodotObject) return true;
        MethodInfo m = d.Method;
        if (!MethodIsUi.TryGetValue(m, out bool ui))
        {
            for (Type? t = m.DeclaringType; t != null && !ui; t = t.DeclaringType) ui = IsGodotType(t);   // includes lambdas inside node classes
            MethodIsUi[m] = ui;
        }
        return ui;
    }

    /// Removes the subscribers of a delegate that belong to screen nodes. Returned unchanged if there are none.
    private static Delegate? Filter(Delegate d)
    {
        if (FilterCache.TryGetValue(d, out Delegate? r)) return r;
        Delegate[] list = d.GetInvocationList();
        Delegate[] keep = list.Where(x => !IsUiDelegate(x)).ToArray();
        r = keep.Length == list.Length ? d : keep.Length == 0 ? null : Delegate.Combine(keep);
        FilterCache[d] = r;
        return r;
    }

    public sealed class StripReport
    {
        public int NodeRefsCleared, DelegatesChanged, UiSubscribersRemoved, NodeRefsInArrays, UiDelegatesInArrays;
        public Dictionary<string, int> Where = new();
    }

    /// For every object in the snapshot: fields pointing at screen nodes are cleared, screen subscribers are removed from events.
    /// Only fields of plain objects are changed; those in arrays are only counted. Restoring the first snapshot undoes all of it. With apply=false it only counts and changes nothing.
    public static StripReport StripUi(Snap s, bool apply)
    {
        StripReport rep = new StripReport();
        for (int k = 0; k < s.Count; k++)
        {
            object o = s.Obj[k]; TypeInfo i = s.Ti[k];
            if (i.Mode is 1 or 6)
            {
                ref byte d = ref Data(o);
                for (int x = 0; x < i.Refs.Length; x++)
                {
                    ref object? slot = ref RefAt(ref d, i.Refs[x]);
                    object? v = slot;
                    if (v == null) continue;
                    if (v is GodotObject) { if (apply) slot = null; rep.NodeRefsCleared++; Note(rep, i, x, "node"); }
                    else if (v is Delegate del)
                    {
                        Delegate? f = Filter(del);
                        if (ReferenceEquals(f, del)) continue;
                        rep.UiSubscribersRemoved += del.GetInvocationList().Length - (f?.GetInvocationList().Length ?? 0);
                        if (apply) slot = f;
                        rep.DelegatesChanged++; Note(rep, i, x, "event");
                    }
                }
            }
            else if (i.Mode == 3)
            {
                Array a = (Array)o;
                ref byte d = ref Unsafe.Add(ref Data(o), ArrayData);
                for (int j = 0; j < a.Length; j++)
                {
                    object? v = RefAt(ref d, (nint)j * 8);
                    if (v is GodotObject) { rep.NodeRefsInArrays++; string n = "array " + i.T + " -> node"; rep.Where[n] = rep.Where.GetValueOrDefault(n) + 1; }
                    else if (v is Delegate del && !ReferenceEquals(Filter(del), del)) { rep.UiDelegatesInArrays++; string n = "array " + i.T + " -> ui delegate"; rep.Where[n] = rep.Where.GetValueOrDefault(n) + 1; }
                }
            }
        }
        return rep;
    }

    private static void Note(StripReport rep, TypeInfo i, int x, string kind)
    {
        string n = kind + " " + i.T.Name + "." + string.Join(".", i.Paths[x].Select(f => f.Name));
        rep.Where[n] = rep.Where.GetValueOrDefault(n) + 1;
    }

    // ---------- statistics ----------

    /// Per type: object count and bytes. Only objects that get saved are counted. If the graph is too large to finish, the part reached so far is counted.
    public static List<(string Type, int Count, long Bytes)> Histogram(out bool complete)
    {
        int n;
        try { n = Walk(); complete = true; }
        catch (InvalidOperationException) { n = _count; complete = false; }
        Dictionary<string, (int, long)> d = new();
        for (int k = 0; k < n; k++)
        {
            TypeInfo i = Info(_queue[k].GetType());
            if (!Saved(_queue[k], i)) continue;
            string nm = i.T.ToString();
            (int a, long b) = d.GetValueOrDefault(nm);
            d[nm] = (a + 1, b + (long)Size(_queue[k], i));
        }
        return d.Select(x => (x.Key, x.Value.Item1, x.Value.Item2)).ToList();
    }

    /// For each type, the reference chain it was first reached through (to tell why something ended up in the snapshot).
    public static List<string> FirstPaths(Func<Type, bool> want, int max)
    {
        int[] parent = new int[Walk() + 1024];
        int n = Walk(parent);
        HashSet<Type> seen = new(); List<string> res = new();
        for (int k = 0; k < n && res.Count < max; k++)
        {
            Type t = _queue[k].GetType();
            if (!want(t) || !seen.Add(t)) continue;
            string s = t.ToString(); int c = k;
            for (int depth = 0; depth < 6 && c >= Roots.Count; depth++) { c = parent[c]; s += " <- " + _queue[c].GetType().Name; }
            res.Add(s);
        }
        return res;
    }

    /// For every reachable object of the wanted kind (not only the first of its type): the reference chain it was reached through.
    public static List<string> PathsTo(Func<object, bool> want, int max, int depth)
    {
        int[] parent = new int[Walk() + 1024];
        int n = Walk(parent);
        List<string> res = new();
        for (int k = 0; k < n && res.Count < max; k++)
        {
            if (!want(_queue[k])) continue;
            string s = _queue[k].GetType().Name; int c = k;
            for (int d = 0; d < depth && c >= Roots.Count; d++) { c = parent[c]; s += " <- " + _queue[c].GetType().Name; }
            res.Add(s);
        }
        return res;
    }

    /// Start-up self-test: uses a few small classes of known layout to verify that reading runtime internals works on this runtime.
    public static bool SelfTest(out string detail)
    {
        try
        {
            object a = new object(), c = "x";
            ProbeA p = new ProbeA { A = a, B = 0x1122334455667788, C = c, S = new ProbeS { X = 7, R = a } };
            TypeInfo i = Info(typeof(ProbeA));
            int before = LayoutMismatches;
            Validate(p, i);
            bool ok = LayoutMismatches == before && i.Refs.Length == 3;
            ProbeA q = (ProbeA)Clone(p);
            p.A = null; p.B = 1; p.C = null; p.S = default;
            CopyFields(q, p, i);
            ok &= ReferenceEquals(p.A, a) && p.B == 0x1122334455667788 && ReferenceEquals(p.C, c) && p.S.X == 7 && ReferenceEquals(p.S.R, a);
            ok &= Marshal.ReadInt32(typeof(ProbeB).TypeHandle.Value + 4) == 16 + 24;
            ok &= Marshal.ReadInt32(typeof(object).TypeHandle.Value + 4) == 24;
            object[] arr = { a, c };
            TypeInfo ai = Info(typeof(object[]));
            before = LayoutMismatches;
            Validate(arr, ai);
            ok &= LayoutMismatches == before && ai.Mode == 3 && ai.ElemSize == 8;
            ok &= (ushort)Marshal.ReadInt16(typeof(int[]).TypeHandle.Value) == 4 && (ushort)Marshal.ReadInt16(typeof(ProbeS[]).TypeHandle.Value) == 16;
            detail = ok ? "ok" : "layout self-test failed: " + string.Join("; ", LayoutErrors);
            return ok;
        }
        catch (Exception e) { detail = e.ToString(); return false; }
    }

    private sealed class ProbeA { public object? A; public long B; public object? C; public ProbeS S; }
#pragma warning disable CS0649
    private sealed class ProbeB { public long A, B, C; }
#pragma warning restore CS0649
    private struct ProbeS { public long X; public object? R; }
}
