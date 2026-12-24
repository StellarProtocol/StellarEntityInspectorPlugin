using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.EntityInspector;

// Wardrobe tab — the APPEARANCE panel above WEARING (approved 2026-12-24, option A; spec _scratch/prototypes/
// entityinspector-character-code-APPROVED.md). Same house look as WEARING: caption + Nearby / Profile tag, then one row —
// "<Gender> · Body size <S|M|L>" (or the amber far line / muted "Couldn't load their profile") on the left, the fixed 170 px
// Primary pill "Copy character code" on the right — and its OWN feedback line, so the outfit footer and this one never
// overwrite each other. The pill flashes green "✓ Copied" for ~1 s, the footer shows ~3 s (same timings as the outfit pill).
// Gender + body size are shown because the game only takes a character code on a character of the same gender, and a
// different body size costs an item. The click lives in Plugin.Wardrobe.CharacterCode.cs.
//
// Perf: the summary is two dictionary lookups per 10 Hz tick (the broadcast attr map) and is rebuilt only when a value or
// the language changes.
public sealed partial class Plugin
{
    private static readonly string[] SizeLetters = { "", "S", "M", "L" };

    private enum SummaryTone : byte { Text, Caution, Muted }

    private string _apSummary = "";
    private SummaryTone _apTone = SummaryTone.Text;
    private EntityId _apTarget = EntityId.None;
    private int _apGender = -1, _apSize = -1;
    private object? _apLang;
    private string _apFarCache = "";
    private long _apFarAge = long.MinValue;

    // The Wardrobe tab body: APPEARANCE, then the WEARING panel (its list viewport gives up the height APPEARANCE takes, so
    // the tab — and every KeepAlive tab sharing its slot — keeps its size).
    private HudElement BuildWardrobeTab() => new ColumnElement(new HudElement[]
    {
        BuildAppearancePanel(),
        BuildWardrobeBody(),
    }, Gap: PanelGap);

    private HudElement BuildAppearancePanel() => CaptionedPanel(() => _loc.T("ei.appearance.caption"), NoHint,
        DataTag(AppearanceTag, TagCaptionH),
        new HudElement[]
        {
            // As WEARING's summary row: the 20 px line dropped 4 px onto the 28 px pill's centre line.
            new RowElement(new HudElement[]
            {
                new CellElement(new ColumnElement(new HudElement[]
                {
                    new SpacerElement(0f, (PillH - StateLineH) / 2f),
                    StateLine(() => _apSummary, AppearanceSummaryColor),
                }, Gap: 0.01f), Weight: 1f),
                CopyCharacterCodePill(),
            }, Gap: 6f),
            StateLine(CharFooter, CharFooterColor),
        });

    private bool AppearanceFar() => _isRemote && !IsSelf && !IsFrozen;

    private TagKind AppearanceTag()
    {
        if (!_target.IsPlayer || IsSelf || IsFrozen) return TagKind.None;
        if (_isRemote) return CharNoData() ? TagKind.None : TagKind.Profile;   // state 8: no tag
        return TagKind.Nearby;
    }

    private ColorRgba? AppearanceSummaryColor() => _apTone switch
    {
        SummaryTone.Caution => CautionColor(),
        SummaryTone.Muted   => MutedColor(),
        _                   => TextColor(),
    };

    private bool CharFlashing() => Environment.TickCount64 - _ccCopiedAtMs < ChipFlashMs;

    // Primary pill → success wash + green "✓ Copied" for ~1 s; recessed (not clickable) in state 8 / with no target.
    private HudElement CopyCharacterCodePill()
    {
        var solid = new SolidLabelCache();
        var green = new ContrastCache();
        ColorRgba Fill() => CharFlashing() ? Over(SuccessColor() with { A = ChipWashAlpha }, PanelColor()) : PrimaryFill();
        return PillButton(
            () => CharFlashing() ? _loc.T("ei.wardrobe.codeCopied") : _loc.T("ei.appearance.codeButton"),
            Fill,
            () => CharFlashing() ? green.Get(SuccessColor(), Fill(), PillMinContrast) : solid.Get(PrimaryFill()),
            CopyCharacterCode, CharCodePillW - 2f * PillPadX, PanelColor,
            () => _target.IsPlayer && !(AppearanceFar() && CharNoData()));
    }

    private string CharFooter() => Environment.TickCount64 - _ccFooterAtMs < CopyFooterMs ? _ccFooter : "";

    private ColorRgba? CharFooterColor() => _ccFooterTone switch
    {
        FooterTone.Caution => CautionColor(),
        FooterTone.Danger  => Menu.Danger,
        _                  => SuccessColor(),
    };

    private string GenderName(int g) => g switch
    {
        1 => _loc.T("ei.appearance.male"),
        2 => _loc.T("ei.appearance.female"),
        _ => "",
    };

    // Called from RebuildWardrobe (10 Hz while the Wardrobe tab shows).
    private void RebuildAppearance()
    {
        if (_target != _apTarget)
        {
            // New subject: forget what the last copy learned and any state-8 / feedback of the previous player.
            _apTarget = _target;
            _ccKnownGender = _ccKnownSize = 0;
            _ccNoDataTarget = EntityId.None;
            _ccCopiedAtMs = _ccFooterAtMs = long.MinValue / 2;
            _apGender = _apSize = -1;
        }
        if (!_target.IsPlayer) { _apSummary = ""; _apTone = SummaryTone.Text; return; }
        if (AppearanceFar())
        {
            _apGender = _apSize = -1;
            if (CharNoData()) { _apSummary = _loc.T("ei.appearance.noProfile"); _apTone = SummaryTone.Muted; }
            else { _apSummary = FarAppearanceLine(); _apTone = SummaryTone.Caution; }
            return;
        }
        int g = (int)AttrOr(AttrGenderId, 0), s = (int)AttrOr(AttrBodySizeId, 0);
        if (g is not (1 or 2)) g = _ccKnownGender;
        if (s is < 1 or > 3) s = _ccKnownSize;
        var lang = _loc.T("ei.appearance.caption");
        _apTone = SummaryTone.Text;
        if (g == _apGender && s == _apSize && ReferenceEquals(lang, _apLang)) return;
        _apGender = g; _apSize = s; _apLang = lang;
        var gender = GenderName(g);
        var size = s is >= 1 and <= 3 ? _loc.TFormat("ei.appearance.bodySize", SizeLetters[s]) : "";
        _apSummary = gender.Length > 0 && size.Length > 0 ? gender + " · " + size : gender.Length > 0 ? gender : size;
    }

    // "Far · profile, N min ago" (amber) — rebuilt only when the minute changes.
    private string FarAppearanceLine()
    {
        long age = ProfileAgeMinutes();
        if (age == _apFarAge && _apFarCache.Length > 0) return _apFarCache;
        _apFarAge = age;
        _apFarCache = age < 0 ? _loc.T("ei.appearance.far")
                    : age == 0 ? _loc.T("ei.appearance.farNow")
                    : _loc.TFormat("ei.appearance.farAge", age);
        return _apFarCache;
    }
}
