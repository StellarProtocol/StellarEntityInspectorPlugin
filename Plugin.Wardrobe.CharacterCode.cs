using System;
using System.Globalization;
using System.Text;
using Stellar.Abstractions.Domain;

namespace Stellar.EntityInspector;

// "Copy character code" — the click (approved 2026-12-24, option A; spec _scratch/prototypes/
// entityinspector-character-code-APPROVED.md). The code is the game's own face share text "Star/<base64>", produced by the
// GAME's encoder Z.FaceShareHelper.CreateFaceShareCodeByData(gender, size, faceInfoJson) (face_share_helper.lua:361) — we
// never lay out the bytes ourselves. Two routes, both ending in that one call:
//   • NEARBY (in AOI, self included): the face read in C# off the entity (Plugin.Wardrobe.CharacterCode.Read.cs) → JSON →
//     one synchronous Lua chunk. Only ints and a JSON string built from ints reach Lua — never player text.
//   • PROFILE (far, or the nearby read failed): all-Lua, async — AsyncGetSocialData(Base|Face, charId) inside the game's
//     create_coro_xpcall, the reply's basicData.gender/bodySize + faceData.faceInfo/colorInfo copied into string-keyed
//     tables, cjson-encoded, encoded. The coroutine parks its result in a global; the 10 Hz tab tick polls it (≤ 5 s).
// ⚠️ CreateFaceShareCodeByData runs FaceVM.UpdateFaceServerDataByData, which REPLACES face_data.faceServerOptionDict_ — the
// viewer's own face-editor baseline. Every call saves that table reference and puts it back (InitFaceServerOption assigns
// a fresh table, so restoring the reference restores the cache exactly).
// Result handshake: each request bumps __stellar_ei_cc_req; the chunk writes "<status>|g|s|viewerG|viewerS|<code>" to
// __stellar_ei_cc only while its request is still the current one, so a late reply after a timeout / retarget is dropped.
//
// Perf: click-only, plus one global read per 100 ms tick while a profile request is in flight.
public sealed partial class Plugin
{
    private const float CharCodePillW = 170f;                // spec: same width in every state / locale
    private const string LuaCharOut = "__stellar_ei_cc", LuaCharReq = "__stellar_ei_cc_req";
    private const long CharProfileTimeoutMs = 5_000;
    private const long CharNoDataRetryMs = 30_000;           // state 8 (pill disabled) lifts after this, so a retry is possible

    private long _ccCopiedAtMs = long.MinValue / 2, _ccFooterAtMs = long.MinValue / 2;
    private string _ccFooter = "";
    private FooterTone _ccFooterTone = FooterTone.Success;
    private bool _ccPending, _ccWarned;
    private long _ccPendingSince;
    private int _ccSeq;
    private EntityId _ccReqTarget = EntityId.None;
    private EntityId _ccNoDataTarget = EntityId.None;
    private long _ccNoDataAtMs;
    private int _ccKnownGender, _ccKnownSize;                // learned from the last copy of the current target (0 = unknown)
    private readonly StringBuilder _ccLua = new(4096);       // reused: built only on click

    // Shared Lua helpers (one copy per chunk): enum normalisers (a proto enum may surface as its name), the guarded encoder
    // and the result writer. The viewer's own gender / body size come from CharSerialize.charBase (as face_data does).
    private const string CharLuaHelpers =
        "local function gd(v) if type(v)=='number' then return v end v=tostring(v or '') " +
        "if v:find('GenderMale',1,true) then return 1 elseif v:find('GenderFemale',1,true) then return 2 end return tonumber(v) or 0 end\n" +
        "local function bs(v) if type(v)=='number' then return v end v=tostring(v or '') " +
        "if v:find('BodySizeS',1,true) then return 1 elseif v:find('BodySizeM',1,true) then return 2 " +
        "elseif v:find('BodySizeL',1,true) then return 3 end return tonumber(v) or 0 end\n" +
        "local function enc(g,s,json) local fd=Z.DataMgr.Get('face_data') local saved=fd and fd.faceServerOptionDict_\n" +
        "local ok,c=pcall(Z.FaceShareHelper.CreateFaceShareCodeByData,g,s,json)\n" +
        "if fd then fd.faceServerOptionDict_=saved end\n" +
        "if ok and type(c)=='string' and c~='' then return c end return nil end\n" +
        "local function put(seq,st,g,s,c) if rawget(_G,'" + LuaCharReq + "')~=seq then return end\n" +
        "local cs=Z.ContainerMgr and Z.ContainerMgr.CharSerialize local cb=cs and cs.charBase\n" +
        "local vg=cb and gd(cb.gender) or 0 local vs=cb and bs(cb.bodySize) or 0\n" +
        "rawset(_G,'" + LuaCharOut + "',st..'|'..math.floor(g or 0)..'|'..math.floor(s or 0)..'|'..math.floor(vg)..'|'..math.floor(vs)..'|'..(c or '')) end\n";

    private void CopyCharacterCode()
    {
        if (_ccPending || !_target.IsPlayer) return;     // a profile request is in flight: the click is swallowed
        if (!_services.Lua.Ready) { CharFailed("Lua not ready"); return; }
        _ccReqTarget = _target;
        int seq = ++_ccSeq;
        long uuid = _target.Value;
        bool far = _isRemote && !IsSelf;
        if (!far && TryReadNearbyFace(uuid, out int g, out int s, out string json))
        {
            RunNearbyChunk(seq, uuid, g, s, json);
            string? raw = null;
            try { raw = _services.Lua.ReadGlobalString(LuaCharOut); } catch (Exception ex) { WarnCharacterOnce(ex.Message); }
            ClearCharGlobals();
            if (raw != null && FinishCharacterCode(raw, profile: false)) return;
            // The nearby encode failed → one more try through the profile route before reporting a failure.
        }
        StartProfileRequest(seq, uuid >> 16);
    }

    private void RunNearbyChunk(int seq, long uuid, int g, int s, string json)
    {
        var sb = _ccLua.Clear();
        sb.Append("rawset(_G,'").Append(LuaCharOut).Append("',nil) rawset(_G,'").Append(LuaCharReq).Append("',").Append(I(seq))
          .Append(") pcall(function()\n").Append(CharLuaHelpers);
        sb.Append("local g,s=").Append(I(g)).Append(',').Append(I(s)).Append('\n');
        // Gender / body size the C# typed read missed: the same attrs through GetLuaAttr (framework PosingLua precedent).
        sb.Append("if g==0 or s<1 or s>3 then pcall(function() local e=Z.EntityMgr:GetEntity(").Append(L(uuid)).Append(")\n")
          .Append("if g==0 then local a=e:GetLuaAttr(Z.PbAttrEnum('AttrGender')) g=gd(a and a.Value) end\n")
          .Append("if s<1 or s>3 then local a=e:GetLuaAttr(Z.PbAttrEnum('AttrBodySize')) s=bs(a and a.Value) end end) end\n");
        sb.Append("local c=enc(g,s,'").Append(json).Append("')\n");   // json = digits, braces, quotes, colons, commas only
        sb.Append("put(").Append(I(seq)).Append(",c and 'ok' or 'fail',g,s,c)\nend)");
        try { _services.Lua.DoString(sb.ToString()); }
        catch (Exception ex) { WarnCharacterOnce(ex.Message); }
    }

    private void StartProfileRequest(int seq, long charId)
    {
        var sb = _ccLua.Clear();
        sb.Append("rawset(_G,'").Append(LuaCharOut).Append("',nil) rawset(_G,'").Append(LuaCharReq).Append("',").Append(I(seq))
          .Append(") pcall(function()\n").Append(CharLuaHelpers);
        string sq = I(seq);
        // Mask built like personalzone_main_view.lua:157 (Base + Face); isSilent=true → no game error tip on failure.
        sb.Append("local cjson=require('cjson')\n")
          .Append("Z.CoroUtil.create_coro_xpcall(function()\n")
          .Append("local vm=Z.VMMgr.GetVM('social') local sdt=Z.ConstValue.SocialDataType\n")
          .Append("local mask=vm.GetSocialDataTypeMask(sdt.SocialDataTypeBase,0)\n")
          .Append("mask=vm.GetSocialDataTypeMask(sdt.SocialDataTypeFace,mask)\n")
          .Append("local src=Z.CancelSource.Rent()\n")
          .Append("local sd=vm.AsyncGetSocialData(mask,").Append(L(charId)).Append(",src:CreateToken(),true)\n")
          .Append("src:Recycle()\n")
          .Append("local b=sd and sd.basicData local f=sd and sd.faceData\n")
          .Append("if not b or not f then put(").Append(sq).Append(",'nodata',0,0,(sd and 'f' or 'sd')..' missing') return end\n")
          .Append("local g=gd(b.gender) local s=bs(b.bodySize) if s<1 or s>3 then s=bs(f.bodySize) end\n")
          .Append("local fi,ci={},{}\n")
          .Append("for k,v in pairs(f.faceInfo or {}) do fi[tostring(k)]=tonumber(v) or 0 end\n")
          .Append("for k,v in pairs(f.colorInfo or {}) do ci[tostring(k)]={x=tonumber(v.x) or 0,y=tonumber(v.y) or 0,z=tonumber(v.z) or 0} end\n")
          .Append("local c=enc(g,s,cjson.encode({faceInfo=fi,colorInfo=ci}))\n")
          .Append("put(").Append(sq).Append(",c and 'ok' or 'fail',g,s,c)\n")
          .Append("end,function(e) put(").Append(sq).Append(",'err',0,0,(string.gsub(tostring(e),'[|\\r\\n]',' '))) end)()\n")
          .Append("end)");
        try
        {
            _services.Lua.DoString(sb.ToString());
            _ccPending = true;
            _ccPendingSince = Environment.TickCount64;
        }
        catch (Exception ex) { CharFailed(ex.Message); }
    }

    // 10 Hz (RebuildSnapshots, window shown): collects an in-flight profile request's result, or times it out.
    private void TickCharacterCode()
    {
        if (!_ccPending) return;
        string? raw = null;
        try { raw = _services.Lua.ReadGlobalString(LuaCharOut); } catch { /* treated as not-yet */ }
        if (raw != null)
        {
            _ccPending = false;
            ClearCharGlobals();
            FinishCharacterCode(raw, profile: true);
            return;
        }
        if (Environment.TickCount64 - _ccPendingSince < CharProfileTimeoutMs) return;
        _ccPending = false;
        ClearCharGlobals();   // also drops the request id → a reply arriving later writes nothing
        if (_ccReqTarget == _target) CharNoProfile("profile request timed out");
    }

    // Parses "<status>|g|s|viewerG|viewerS|<code or diag>". False = no code (the caller may still try another route).
    private bool FinishCharacterCode(string raw, bool profile)
    {
        if (_ccReqTarget != _target) return true;            // retargeted meanwhile: drop it quietly
        var parts = raw.Split('|', 6);
        string status = parts[0], tail = parts.Length > 5 ? parts[5] : "";
        int g = P(parts, 1), s = P(parts, 2), vg = P(parts, 3), vs = P(parts, 4);
        if (status != "ok" || tail.Length == 0)
        {
            if (!profile) return false;
            if (status is "nodata" or "err") CharNoProfile(status + ": " + tail);
            else CharFailed("encoder returned nothing (profile route)");
            return true;
        }
        tail = tail.Trim();
        var code = tail.StartsWith("Star/", StringComparison.Ordinal) ? tail : "Star/" + tail;
        // Bare code, NO "<Name>'s character " label (unlike the outfit code): the game's paste box only accepts text that
        // STARTS with "Star/" — FaceShareHelper.UseFaceShareCode does string.sub(data,1,#"Star/") and rejects anything else
        // (face_share_helper.lua:237-241). The outfit parser finds "Fashion/" anywhere, so only that code keeps its label.
        try { UnityEngine.GUIUtility.systemCopyBuffer = code; }
        catch (Exception ex)
        {
            if (!_copyWarned) { _copyWarned = true; _services.Log.Warning($"[EntityInspector] clipboard copy failed: {ex.Message}"); }
            CharFailed("clipboard");
            return true;
        }
        if (g > 0) _ccKnownGender = g;
        if (s is >= 1 and <= 3) _ccKnownSize = s;
        _ccNoDataTarget = EntityId.None;
        _ccCopiedAtMs = _ccFooterAtMs = Environment.TickCount64;
        if (g > 0 && vg > 0 && g != vg)
        {
            _ccFooterTone = FooterTone.Caution;                // state 4: their face fits only that gender
            _ccFooter = _loc.TFormat("ei.appearance.codeOtherGender", GenderName(g));
        }
        else if (s is >= 1 and <= 3 && vs is >= 1 and <= 3 && s != vs)
        {
            _ccFooterTone = FooterTone.Caution;                // state 5: switching body size costs an item
            _ccFooter = _loc.TFormat("ei.appearance.codeOtherSize", SizeLetters[s]);
        }
        else
        {
            _ccFooterTone = FooterTone.Success;                // state 3
            _ccFooter = _loc.T("ei.appearance.codeDone");
        }
        return true;
    }

    private static int P(string[] parts, int i)
        => i < parts.Length && int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;

    private static string L(long n) => n.ToString(CultureInfo.InvariantCulture);

    private void ClearCharGlobals()
    {
        try { _services.Lua.DoString("rawset(_G,'" + LuaCharOut + "',nil) rawset(_G,'" + LuaCharReq + "',nil)"); }
        catch { /* best effort */ }
    }

    // State 7: red footer, pill stays normal.
    private void CharFailed(string why)
    {
        WarnCharacterOnce(why);
        _ccCopiedAtMs = long.MinValue / 2;
        _ccFooterAtMs = Environment.TickCount64;
        _ccFooterTone = FooterTone.Danger;
        _ccFooter = _loc.T("ei.appearance.codeFailed");
    }

    // The profile could not be read. Far target → state 8 (muted summary, disabled pill, no footer); a nearby target whose
    // live read AND profile both failed → the state 7 failure footer.
    private void CharNoProfile(string why)
    {
        if (_isRemote && !IsSelf)
        {
            WarnCharacterOnce(why);
            _ccNoDataTarget = _target;
            _ccNoDataAtMs = Environment.TickCount64;
            _ccFooterAtMs = long.MinValue / 2;
        }
        else CharFailed(why);
    }

    private bool CharNoData()
        => _ccNoDataTarget == _target && Environment.TickCount64 - _ccNoDataAtMs < CharNoDataRetryMs;

    private void WarnCharacterOnce(string why)
    {
        if (_ccWarned) return;
        _ccWarned = true;
        _services.Log.Warning($"[EntityInspector] character code failed: {why}");
    }
}
