using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Domain;

namespace Stellar.EntityInspector;

// "Copy outfit code" — the player's HIDDEN wardrobe pieces (show/hide toggles), so the code matches the game's own export
// (FashionShareHelper.EncodeFashionShareCode, fashion_share_helper.lua:159-197): wears in a hidden region (state 2) and
// their colours are dropped, and EVERY entry of the setting dict (1 = shown, 2 = hidden) is appended as {region, intIsOpen}.
// Research: KB Fashion-Show-Hide-State.md / Fashion-Share-Code.md.
//
// The state is NOT on the fashion attr (201 = FashionData) — it is one string per character, settingMap[201] =
// "region=state|region=state|…" (missing region = shown; empty / missing string = all shown). Sources:
//   • SELF: Z.ContainerMgr.CharSerialize.settingData.settingMap[201] (the server copy — the same string the fashion_setting
//     VM's GetCurFashionSettingRegionDict parses), read synchronously on the click. Read-only: never write settings.
//   • ANYONE ELSE (nearby or far — there is no broadcast attr): the social service, AsyncGetSocialData(Base | Setting,
//     charId) — mask like personalzone_main_view.lua:157-161 — inside create_coro_xpcall, like the character code's
//     profile route. The reply is parked in a global; the 10 Hz tab tick polls it (≤ 5 s), then the code is built.
// ⚠️ The social reply's settingMap key type is unverified (int 201 vs string "201") → the chunk tries both and the FIRST
// reply logs one diagnostic line (which key matched, the raw string, or the keys present) to settle it in game.
// Result handshake (same as Plugin.Wardrobe.CharacterCode.cs): each request bumps __stellar_ei_ocs_req; the reply writes
// "<status>|<key>|<diag>|<raw>" to __stellar_ei_ocs only while its request is still current, so a late reply is dropped.
//
// Perf: click-only, plus one global read per 100 ms tick while a request is in flight.
public sealed partial class Plugin
{
    private const string LuaHidOut = "__stellar_ei_ocs", LuaHidReq = "__stellar_ei_ocs_req";
    private const long HidRequestTimeoutMs = 5_000;
    private const int HiddenState = 2;                       // settingMap[201] "region=2" = hidden; 1 / missing = shown

    private bool _ocPending, _ocDiagSelf, _ocDiagProfile;
    private long _ocPendingSince;
    private int _ocSeq;
    private EntityId _ocReqTarget = EntityId.None;
    private readonly List<int> _codeSettings = new(32);      // region, intIsOpen pairs — the game's settingList, in order

    // Shared tail of both chunks: the settings value (a string normally; a {region=state} table handled too) → the result.
    // `m` = the settingMap, `src` = route tag. Only ASCII digits / '=' / '|' and Lua type names ever reach the global.
    private const string HidLuaPick =
        "local function pick(m)\n" +
        "if m==nil then return nil,'nomap','nil' end\n" +
        "local ok,v=pcall(function() return m[201] end) if ok and v~=nil then return v,'int',type(m) end\n" +
        "ok,v=pcall(function() return m['201'] end) if ok and v~=nil then return v,'str',type(m) end\n" +
        "local ks='' pcall(function() local n=0 for k,_ in pairs(m) do n=n+1 if n>20 then break end " +
        "ks=ks..type(k)..':'..tostring(k)..' ' end end)\n" +
        "return nil,'none',type(m)..' keys='..(ks=='' and '-' or ks) end\n" +
        "local function flat(v) if type(v)=='table' then local s='' for r,st in pairs(v) do s=s..tostring(r)..'='..tostring(st)..'|' end return s,'table' end\n" +
        "return tostring(v or ''),type(v) end\n" +
        "local function san(s) return (string.gsub(tostring(s or ''),'[|\\r\\n]',' ')) end\n";

    private bool OutfitCodeBusy() => _ocPending;

    // Fills _codeSettings for the click and returns true when the state is known now; false = a profile request is in
    // flight (the code is built when the reply arrives) or could not be started (then the code was already copied).
    private bool BeginHiddenRead()
    {
        _codeSettings.Clear();
        if (!_target.IsPlayer) return true;                   // no wardrobe settings for non-players: nothing hidden
        if (!_services.Lua.Ready) { FinishOutfitCode(settingsKnown: false); return false; }
        if (IsSelf && TryReadSelfHidden()) return true;
        StartHiddenRequest();
        return false;
    }

    private bool TryReadSelfHidden()
    {
        string chunk =
            "rawset(_G,'" + LuaHidOut + "',nil) pcall(function()\n" + HidLuaPick +
            "local cs=Z.ContainerMgr and Z.ContainerMgr.CharSerialize local sd=cs and cs.settingData\n" +
            "if not sd then return end\n" +
            "local v,k,d=pick(sd.settingMap) local raw,vt=flat(v)\n" +
            "rawset(_G,'" + LuaHidOut + "','ok|'..k..'|'..san(d..' value='..vt)..'|'..raw) end)";
        string? raw = null;
        try
        {
            _services.Lua.DoString(chunk);
            raw = _services.Lua.ReadGlobalString(LuaHidOut);
            _services.Lua.DoString("rawset(_G,'" + LuaHidOut + "',nil)");
        }
        catch (Exception ex) { WarnCodeOnce("hidden-piece read (self): " + ex.Message); }
        return raw != null && ParseHiddenReply(raw, profile: false);
    }

    private void StartHiddenRequest()
    {
        int seq = ++_ocSeq;
        string sq = I(seq);
        long charId = _target.Value >> 16;
        var sb = _codeLua.Clear();
        sb.Append("rawset(_G,'").Append(LuaHidOut).Append("',nil) rawset(_G,'").Append(LuaHidReq).Append("',").Append(sq)
          .Append(") pcall(function()\n").Append(HidLuaPick);
        sb.Append("local function put(seq,s) if rawget(_G,'").Append(LuaHidReq).Append("')~=seq then return end rawset(_G,'")
          .Append(LuaHidOut).Append("',s) end\n");
        // Mask = Base + Setting (SocialDataTypeSetting = 9, const_value.lua:119); isSilent=true → no game error tip.
        sb.Append("Z.CoroUtil.create_coro_xpcall(function()\n")
          .Append("local vm=Z.VMMgr.GetVM('social') local sdt=Z.ConstValue.SocialDataType\n")
          .Append("local mask=vm.GetSocialDataTypeMask(sdt.SocialDataTypeBase,0)\n")
          .Append("mask=vm.GetSocialDataTypeMask(sdt.SocialDataTypeSetting,mask)\n")
          .Append("local src=Z.CancelSource.Rent()\n")
          .Append("local sd=vm.AsyncGetSocialData(mask,").Append(L(charId)).Append(",src:CreateToken(),true)\n")
          .Append("src:Recycle()\n")
          .Append("if not sd then put(").Append(sq).Append(",'nodata|-|sd missing|') return end\n")
          .Append("local st=sd.settingData\n")
          .Append("if not st then put(").Append(sq).Append(",'nodata|-|settingData missing|') return end\n")
          .Append("local v,k,d=pick(st.settingMap) local raw,vt=flat(v)\n")
          .Append("put(").Append(sq).Append(",'ok|'..k..'|'..san(d..' value='..vt)..'|'..raw)\n")
          .Append("end,function(e) put(").Append(sq).Append(",'err|-|'..san(e)..'|') end)()\n")
          .Append("end)");
        try
        {
            _services.Lua.DoString(sb.ToString());
            _ocReqTarget = _target;
            _ocPending = true;
            _ocPendingSince = Environment.TickCount64;
        }
        catch (Exception ex)
        {
            WarnCodeOnce("hidden-piece request: " + ex.Message);
            FinishOutfitCode(settingsKnown: false);
        }
    }

    // 10 Hz (RebuildSnapshots, window shown): collects the in-flight settings request, or times it out.
    private void TickOutfitCode()
    {
        if (!_ocPending) return;
        long age = Environment.TickCount64 - _ocPendingSince;
        // Retargeted, or the window was hidden long past the timeout: drop it quietly (no surprise clipboard write).
        if (_ocReqTarget != _target || age > 3 * HidRequestTimeoutMs) { CancelHiddenRequest(); return; }
        string? raw = null;
        try { raw = _services.Lua.ReadGlobalString(LuaHidOut); } catch { /* treated as not-yet */ }
        if (raw != null)
        {
            CancelHiddenRequest();
            _codeSettings.Clear();
            FinishOutfitCode(settingsKnown: ParseHiddenReply(raw, profile: true));
            return;
        }
        if (age < HidRequestTimeoutMs) return;
        CancelHiddenRequest();   // also drops the request id → a reply arriving later writes nothing
        WarnCodeOnce("hidden-piece request timed out");
        _codeSettings.Clear();
        FinishOutfitCode(settingsKnown: false);
    }

    private void CancelHiddenRequest()
    {
        _ocPending = false;
        try { _services.Lua.DoString("rawset(_G,'" + LuaHidOut + "',nil) rawset(_G,'" + LuaHidReq + "',nil)"); }
        catch { /* best effort */ }
    }

    // "<status>|<key>|<diag>|<raw>" → _codeSettings. True = the state is known (an empty string = all shown).
    private bool ParseHiddenReply(string reply, bool profile)
    {
        var parts = reply.Split('|', 4);
        string status = parts[0], key = parts.Length > 1 ? parts[1] : "", diag = parts.Length > 2 ? parts[2] : "";
        string raw = parts.Length > 3 ? parts[3] : "";
        ref bool logged = ref profile ? ref _ocDiagProfile : ref _ocDiagSelf;
        if (!logged)
        {
            logged = true;   // one line per route per session: settles the settingMap shape on the first in-game test
            _services.Log.Info($"[EntityInspector] outfit code hidden pieces: route={(profile ? "profile" : "self")} " +
                               $"status={status} key={key} map={diag} raw=\"{raw}\"");
        }
        if (status != "ok") { WarnCodeOnce("hidden-piece read: " + status + " " + diag); return false; }
        ParseSettingString(raw, _codeSettings);
        return true;
    }

    // "region=state|…" → (region, state) pairs in string order, like GetCurFashionSettingRegionDict: malformed parts are
    // skipped, a repeated region keeps its LAST state (dict semantics), capped at the encoder's 255 settings.
    private static void ParseSettingString(string s, List<int> into)
    {
        into.Clear();
        foreach (var part in s.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0
                || !int.TryParse(part.AsSpan(0, eq).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int region)
                || !int.TryParse(part.AsSpan(eq + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int state)
                || state is < 0 or > 255) continue;
            int at = -1;
            for (int i = 0; i < into.Count; i += 2) if (into[i] == region) { at = i; break; }
            if (at >= 0) { into[at + 1] = state; continue; }
            if (into.Count / 2 >= MaxCodeItems) continue;
            into.Add(region); into.Add(state);
        }
    }

    private bool RegionHidden(int region)
    {
        for (int i = 0; i < _codeSettings.Count; i += 2)
            if (_codeSettings[i] == region) return _codeSettings[i + 1] == HiddenState;
        return false;
    }
}
