using System;
using System.Globalization;
using System.Reflection;
using System.Text;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Stellar.Abstractions.Services;

namespace Stellar.EntityInspector;

// "Copy character code" — the NEARBY read: the inspected player's face straight off their ZEntity (attr AttrFaceData=183,
// a Zproto.FaceData broadcast to everyone in range), turned into the JSON string Z.FaceShareHelper.CreateFaceShareCodeByData
// takes: {"faceInfo":{"<enum>":<int>,…},"colorInfo":{"<enum>":{"x":<int>,"y":<int>,"z":<int>},…}} — the RAW server ints, the
// game converts them itself. String keys: integer keys make cjson treat the table as a sparse array.
//
// The read uses the shield/threat technique ladder (KB Monster-Shield-Tracking.md "Read path"), cached once proven:
//   1. typed ZEntity.GetAttr<FaceData>(EAttrType, bool) — the open GetAttr<T> closed over the interop FaceData type. There
//      is no compiled GetAttr<FaceData>, but FaceData is a reference type, so IL2CPP serves it through the shared generic
//      code (same as GetAttr<RepeatedField<ShieldInfo>>, validated).
//   2. native get_Value on the Zproto.IAttr wrapper GetLuaAttr(183) hands back (managed reflection on that interface proxy
//      sees no members), re-wrapped as the interop FaceData through its (IntPtr) constructor.
// MapField walk: MapField<int,int> / MapField<int,IntVec3> have TryGetValue compiled but no usable managed enumeration, so
// every Zproto.EFaceDataType value (68 in S4) is probed. IntVec3 is a blittable STRUCT → X/Y/Z read as field-or-property.
// FaceData is pooled (IObjPooled): read on the click, keep no reference. All reflection handles are bound once.
//
// Perf: click-only. ~140 reflection invokes + one string build per click, nothing per frame or per poll.
public sealed partial class Plugin
{
    private const int AttrGenderId = 181, AttrFaceDataId = 183, AttrBodySizeId = 185;

    private bool _ccReadResolved;
    private Type? _ccEntMgrType;
    private PropertyInfo? _ccEntMgrInstance;      // ZEntityMgr.Instance (static) — the accessor that resolves every entity
    private MethodInfo? _ccGetEntity;             // ZEntityMgr.GetEntity(long)
    private MethodInfo? _ccGetAttrFace;           // T1: ZEntity.GetAttr<FaceData>(EAttrType, bool)
    private MethodInfo? _ccGetAttrInt;            // ZEntity.GetAttr<int>(EAttrType, bool) — gender / body size
    private MethodInfo? _ccGetLuaAttr;            // ZEntity.GetLuaAttr(int) → Zproto.IAttr (T2 input)
    private Type? _ccFaceType;                    // Zproto.FaceData (interop)
    private PropertyInfo? _ccFaceInfo, _ccColorInfo, _ccFaceBodySize;
    private object? _ccAttrFaceBox, _ccAttrGenderBox, _ccAttrBodyBox;
    private int[] _ccFaceKeys = Array.Empty<int>();
    private int _ccFaceTech;                      // 0 = not proven yet, else the technique that returned a FaceData
    private Type? _ccIntMapType, _ccVecMapType;
    private MethodInfo? _ccIntTryGet, _ccVecTryGet;
    private Type? _ccVecType;
    private MemberInfo? _ccVecX, _ccVecY, _ccVecZ;
    private readonly StringBuilder _ccJson = new(2048);
    private readonly object?[] _ccTryArgs = new object?[2];

    private void ResolveCharacterRead()
    {
        if (_ccReadResolved) return;
        _ccReadResolved = true;
        try
        {
            var entMgr = StellarInterop.FindType("Panda.ZGame.ZEntityMgr");
            var entType = StellarInterop.FindType("Panda.ZGame.ZEntity");
            var attrEnum = StellarInterop.FindType("Zproto.EAttrType");
            _ccFaceType = StellarInterop.FindType("Zproto.FaceData");
            if (entMgr == null || entType == null || attrEnum == null || _ccFaceType == null)
            {
                _services.Log.Warning($"[EntityInspector] character code: type resolve failed entMgr={entMgr != null} " +
                                      $"ent={entType != null} attr={attrEnum != null} face={_ccFaceType != null}");
                return;
            }
            _ccEntMgrType = entMgr;
            _ccEntMgrInstance = entMgr.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            foreach (var m in entMgr.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (m.Name == "GetEntity" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(long))
                { _ccGetEntity = m; break; }
            foreach (var m in entType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name == "GetAttr" && m.IsGenericMethodDefinition && m.GetParameters() is { Length: 2 } ps
                    && ps[0].ParameterType == attrEnum && ps[1].ParameterType == typeof(bool) && _ccGetAttrFace == null)
                {
                    _ccGetAttrFace = m.MakeGenericMethod(_ccFaceType);   // never <object> (perf rule): the closed interop type
                    _ccGetAttrInt = m.MakeGenericMethod(typeof(int));
                }
                else if (m.Name == "GetLuaAttr" && m.GetParameters() is { Length: 1 } lp && lp[0].ParameterType == typeof(int))
                    _ccGetLuaAttr = m;
            }
            _ccAttrFaceBox = Enum.ToObject(attrEnum, AttrFaceDataId);
            _ccAttrGenderBox = Enum.ToObject(attrEnum, AttrGenderId);
            _ccAttrBodyBox = Enum.ToObject(attrEnum, AttrBodySizeId);
            const BindingFlags inst = BindingFlags.Public | BindingFlags.Instance;
            _ccFaceInfo = _ccFaceType.GetProperty("FaceInfo", inst);
            _ccColorInfo = _ccFaceType.GetProperty("ColorInfo", inst);
            _ccFaceBodySize = _ccFaceType.GetProperty("BodySize", inst);
            if (StellarInterop.FindType("Zproto.EFaceDataType") is { IsEnum: true } keyEnum)
            {
                var vals = Enum.GetValues(keyEnum);
                var keys = new int[vals.Length];
                int n = 0;
                foreach (var v in vals) { int k = Convert.ToInt32(v, CultureInfo.InvariantCulture); if (k > 0) keys[n++] = k; }
                Array.Resize(ref keys, n);
                _ccFaceKeys = keys;
            }
            _services.Log.Info($"[EntityInspector] character code read: getEntity={_ccGetEntity != null} t1={_ccGetAttrFace != null} " +
                               $"luaAttr={_ccGetLuaAttr != null} faceInfo={_ccFaceInfo != null} colorInfo={_ccColorInfo != null} keys={_ccFaceKeys.Length}");
        }
        catch (Exception ex) { _services.Log.Warning($"[EntityInspector] character code read resolve: {ex.Message}"); }
    }

    // The inspected player's live face as the encoder's JSON + their gender / body size (0 = unknown). False = no nearby
    // data (not in range, or every technique failed) → the caller falls back to the profile route.
    private bool TryReadNearbyFace(long uuid, out int gender, out int bodySize, out string json)
    {
        gender = 0; bodySize = 0; json = "";
        ResolveCharacterRead();
        if (_ccGetEntity == null || _ccFaceInfo == null || _ccColorInfo == null || _ccFaceKeys.Length == 0) return false;
        object? ent;
        try
        {
            var mgr = _ccEntMgrInstance?.GetValue(null) ?? StellarInterop.GetSingleton(_ccEntMgrType);
            ent = mgr == null ? null : _ccGetEntity.Invoke(mgr, new object[] { uuid });
        }
        catch { return false; }
        if (ent == null) return false;

        gender = ReadIntAttr(ent, _ccAttrGenderBox);
        var face = AcquireFace(ent);
        if (face == null) return false;
        try
        {
            int fs = _ccFaceBodySize?.GetValue(face) is int b ? b : 0;
            bodySize = fs is >= 1 and <= 3 ? fs : ReadIntAttr(ent, _ccAttrBodyBox);
            var faceInfo = _ccFaceInfo.GetValue(face);
            var colorInfo = _ccColorInfo.GetValue(face);
            if (faceInfo == null || !BindMapHandles(faceInfo, colorInfo)) return false;
            int found = BuildFaceJson(faceInfo, colorInfo);
            if (found == 0) { WarnCharacterOnce("nearby face data had no options"); return false; }
            json = _ccJson.ToString();
            return true;
        }
        catch (Exception ex) { WarnCharacterOnce("nearby read: " + ex.Message); return false; }
    }

    private int ReadIntAttr(object ent, object? box)
    {
        if (_ccGetAttrInt == null || box == null) return 0;
        try { return _ccGetAttrInt.Invoke(ent, new[] { box, (object)true }) is int v ? v : 0; }
        catch { return 0; }
    }

    private object? AcquireFace(object ent)
    {
        if (_ccFaceTech != 0) return RunFaceTechnique(ent, _ccFaceTech);
        for (int t = 1; t <= 2; t++)
            if (RunFaceTechnique(ent, t) is { } face) { _ccFaceTech = t; return face; }
        return null;
    }

    private object? RunFaceTechnique(object ent, int tech)
    {
        try
        {
            if (tech == 1)
                return _ccGetAttrFace == null || _ccAttrFaceBox == null ? null
                     : _ccGetAttrFace.Invoke(ent, new[] { _ccAttrFaceBox, (object)true });
            if (_ccGetLuaAttr?.Invoke(ent, new object[] { AttrFaceDataId }) is not Il2CppObjectBase iattr) return null;
            IntPtr ptr = IL2CPP.Il2CppObjectBaseToPtr(iattr);
            if (ptr == IntPtr.Zero) return null;
            IntPtr method = IntPtr.Zero;
            for (IntPtr k = IL2CPP.il2cpp_object_get_class(ptr); k != IntPtr.Zero && method == IntPtr.Zero; k = IL2CPP.il2cpp_class_get_parent(k))
                method = IL2CPP.il2cpp_class_get_method_from_name(k, "get_Value", 0);
            if (method == IntPtr.Zero) return null;
            IntPtr exc = IntPtr.Zero, res;
            unsafe { res = IL2CPP.il2cpp_runtime_invoke(method, ptr, (void**)null, ref exc); }
            if (exc != IntPtr.Zero || res == IntPtr.Zero) return null;
            return Activator.CreateInstance(_ccFaceType!, res);   // interop reference proxies expose an (IntPtr) ctor
        }
        catch { return null; }
    }

    // TryGetValue off each map's runtime type (closed interop MapField<int,…>), re-bound only if the type changes.
    private bool BindMapHandles(object faceInfo, object? colorInfo)
    {
        var it = faceInfo.GetType();
        if (it != _ccIntMapType) { _ccIntMapType = it; _ccIntTryGet = FindTryGet(it); }
        if (colorInfo != null)
        {
            var vt = colorInfo.GetType();
            if (vt != _ccVecMapType) { _ccVecMapType = vt; _ccVecTryGet = FindTryGet(vt); }
        }
        if (_ccIntTryGet == null) WarnCharacterOnce("MapField.TryGetValue not found on " + it.Name);
        return _ccIntTryGet != null;
    }

    private static MethodInfo? FindTryGet(Type t)
    {
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            if (m.Name == "TryGetValue" && m.GetParameters() is { Length: 2 } ps && ps[0].ParameterType == typeof(int)) return m;
        return null;
    }

    // Fills _ccJson; returns how many options were found (face + colour).
    private int BuildFaceJson(object faceInfo, object? colorInfo)
    {
        var sb = _ccJson.Clear().Append("{\"faceInfo\":{");
        int found = 0, n = 0;
        foreach (int key in _ccFaceKeys)
        {
            if (!TryGet(_ccIntTryGet!, faceInfo, key, out var v) || v == null) continue;
            if (n++ > 0) sb.Append(',');
            sb.Append('"').Append(I(key)).Append("\":").Append(I(Convert.ToInt32(v, CultureInfo.InvariantCulture)));
        }
        found += n;
        sb.Append("},\"colorInfo\":{");
        n = 0;
        if (colorInfo != null && _ccVecTryGet != null)
            foreach (int key in _ccFaceKeys)
            {
                if (!TryGet(_ccVecTryGet, colorInfo, key, out var v) || v == null) continue;
                if (!ReadVec(v, out int x, out int y, out int z)) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append('"').Append(I(key)).Append("\":{\"x\":").Append(I(x)).Append(",\"y\":").Append(I(y))
                  .Append(",\"z\":").Append(I(z)).Append('}');
            }
        found += n;
        sb.Append("}}");
        return found;
    }

    private bool TryGet(MethodInfo tryGet, object map, int key, out object? value)
    {
        value = null;
        _ccTryArgs[0] = key; _ccTryArgs[1] = null;
        try
        {
            if (tryGet.Invoke(map, _ccTryArgs) is not true) return false;
            value = _ccTryArgs[1];
            return true;
        }
        catch { return false; }
    }

    // IntVec3 {int X, Y, Z}: a blittable struct in the interop assembly (real fields), or a property proxy — either works.
    private bool ReadVec(object v, out int x, out int y, out int z)
    {
        x = y = z = 0;
        var t = v.GetType();
        if (t != _ccVecType)
        {
            _ccVecType = t;
            _ccVecX = VecMember(t, "X"); _ccVecY = VecMember(t, "Y"); _ccVecZ = VecMember(t, "Z");
        }
        if (_ccVecX == null || _ccVecY == null || _ccVecZ == null) { WarnCharacterOnce("IntVec3 members not found on " + t.Name); return false; }
        x = MemberInt(_ccVecX, v); y = MemberInt(_ccVecY, v); z = MemberInt(_ccVecZ, v);
        return true;
    }

    private static MemberInfo? VecMember(Type t, string name)
        => (MemberInfo?)t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy)
           ?? t.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy);

    private static int MemberInt(MemberInfo m, object o)
        => (m is PropertyInfo p ? p.GetValue(o) : ((FieldInfo)m).GetValue(o)) is int i ? i : 0;
}
