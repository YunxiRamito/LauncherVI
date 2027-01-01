#!/usr/bin/env python3
"""Deterministic generator & validator for Launcher VI launch-profiles.json.

Builds and upgrades 4-language (zh-CN / zh-Hant / en / ja) port profiles directly from:
  1. Canonical `settings-schema --json` exports (Beer, Suspect, LMB, LarpSandwich, GimzzyLarp, Nerr 6.x)
  2. Canonical `clancy.exe --lang zh-CN settings-catalog` TSV export (Clancy)
  3. Verified upstream engine `settings.rs` & real binary env/CLI audits (Vodka Continued, Tequila,
     Darner, VIvidia, Yukibare, Coroq, ByBogdy, larp-upstream, vodka-rdna, EngineHook)

Idempotent: running again against an already-synced launch-profiles.json produces clean, consistent output.
"""

from __future__ import annotations

import argparse
import copy
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from port_profile_i18n import (
    CHOICE_LABELS, JAPANESE_DESCRIPTIONS, L, NEW_OPTION_I18N, SHARED_DESCRIPTIONS,
)

LANGS = ("zh-CN", "zh-Hant", "en", "ja")

# Standard resolution choices used across ports
STD_RESOLUTIONS = [
    "default", "3840x2160", "3440x1440", "2560x1440", "2560x1080",
    "1920x1200", "1920x1080", "1664x936", "1600x900", "1280x720",
]

# Standard frame rate presets (instead of 1000-element enum arrays)
STD_FRAMERATES = ["default", "30", "40", "50", "60", "75", "90", "120", "144", "165", "240", "unlimited"]

# Numeric-range overrides for high-cardinality schema enums so UI renders clean NumberBox controls
NUMERIC_SPEC: dict[str, dict] = {
    "first_person_fov": {"min": 60, "max": 120, "step": 1, "unit": "°", "nullable": True},
    "hdr_peak_nits": {"min": 200, "max": 4000, "step": 50, "unit": "nits", "nullable": True},
    "hdr_game_nits": {"min": 80, "max": 500, "step": 10, "unit": "nits", "nullable": True},
    "hdr_exposure": {"min": 0.05, "max": 4.0, "step": 0.05, "nullable": True},
    "hdr_contrast": {"min": 0.0, "max": 4.0, "step": 0.05, "nullable": True},
    "hdr_highlights": {"min": 0.0, "max": 4.0, "step": 0.05, "nullable": True},
    "hdr_shadows": {"min": 0.0, "max": 4.0, "step": 0.05, "nullable": True},
    "hdr_saturation": {"min": 0.0, "max": 4.0, "step": 0.05, "nullable": True},
    "hdr_highlight_saturation": {"min": 0.0, "max": 4.0, "step": 0.05, "nullable": True},
    "hdr_dither": {"min": 0.0, "max": 4.0, "step": 0.05, "nullable": True},
    "hdr_black_floor": {"min": 0.0, "max": 1.0, "step": 0.05, "nullable": True},
    "hdr_blowout": {"min": 0.0, "max": 1.0, "step": 0.05, "nullable": True},
    "hdr_blowout_restoration": {"min": 0.0, "max": 1.0, "step": 0.05, "nullable": True},
    "hdr_hue_correction": {"min": 0.0, "max": 1.0, "step": 0.05, "nullable": True},
    "hdr_grade_hue_correction": {"min": 0.0, "max": 1.0, "step": 0.05, "nullable": True},
    "hdr_saturation_correction": {"min": 0.0, "max": 1.0, "step": 0.05, "nullable": True},
    "hdr_vignette": {"min": 0.0, "max": 2.0, "step": 0.05, "nullable": True},
    "hdr_grade_strength": {"min": 0.0, "max": 2.0, "step": 0.05, "nullable": True},
    "hdr_white_clip": {"min": 1, "max": 500, "step": 5, "nullable": True},
}

# Curated value subsets for huge non-numeric enums (e.g. % strings)
CURATED_VALUES: dict[str, list[str]] = {
    "frame_rate": STD_FRAMERATES,
    "fov": ["100%", "80%", "90%", "110%", "120%", "130%", "150%"],
    "gamma": ["default", "5", "10", "12", "14", "15", "16", "18", "20", "25"],
    "resolution": STD_RESOLUTIONS,
    "nr_intensity": ["default", "0%", "25%", "50%", "75%", "100%"],
    "nr_structure": ["default", "0%", "25%", "50%", "75%", "100%"],
    "nr_tone": ["default", "0%", "25%", "50%", "75%", "100%"],
    "nr_skin": ["default", "0%", "25%", "50%", "75%", "100%"],
}

# Key aliases to reuse existing 4-language templates cleanly
KEY_ALIASES: dict[str, str] = {
    "object_detail_distance": "lod_scale",
    "texture_distance_all": "tex_lod_scale_global",
    "texture_distance_high_mat": "tex_lod_scale_mat_high",
    "texture_distance_medium_mat": "tex_lod_scale_mat_medium",
    "texture_distance_low_mat": "tex_lod_scale_mat_low",
    "texture_distance_buildings": "tex_lod_scale_buildings",
    "texture_distance_objects": "tex_lod_scale_objects",
    "texture_distance_hd_models": "tex_lod_scale_hd",
    "texture_distance_lone_hd": "tex_lod_scale_standalone_hd",
    "texture_distance_distant": "tex_lod_scale_lod",
    "texture_distance_far_1": "tex_lod_scale_slod1",
    "texture_distance_far_2": "tex_lod_scale_slod2",
    "texture_distance_far_3": "tex_lod_scale_slod3",
    "texture_distance_far_4": "tex_lod_scale_slod4",
    "texture_upgrades_a_frame": "max_tex_upgrades_per_frame",
    "decoration_texture_shift": "decoration_resolution_shift",
    "people_texture_limit": "ped_max_texture_quality",
    "people_props_texture_limit": "ped_prop_max_texture_quality",
    "vehicle_texture_limit": "vehicle_max_texture_quality",
    "weapon_texture_limit": "weapon_max_texture_quality",
    "texture_level_bias": "manual_mip_bias",
    "dlss_rr": "ray_reconstruction",
    "fsr4_model": "fsr_version",
    "output": "hdr",
}

PAGE_META = {
    "display": (
        "\uE7F4",
        L("显示与画面", "顯示與畫面", "Display & Picture", "表示と画質"),
        L("分辨率、窗口模式、帧率上限、HDR 与基础画质控制。", "解析度、視窗模式、幀率上限、HDR 與基礎畫質控制。", "Resolution, window mode, frame rate cap, HDR, and core picture settings.", "解像度、ウィンドウモード、フレームレート上限、HDR と基本画質設定。"),
    ),
    "upscaling": (
        "\uE799",
        L("超分与帧生成", "超分與幀生成", "Upscaling & Frame Gen", "超解像とフレーム生成"),
        L("DLSS / FSR / XeSS 超分辨率、光线重建、帧生成与低延迟配置。", "DLSS / FSR / XeSS 超解析度、光線重建、幀生成與低延遲設定。", "DLSS / FSR / XeSS upscaling, Ray Reconstruction, Frame Generation, and latency.", "DLSS / FSR / XeSS 超解像、レイ再構築、フレーム生成、低遅延設定。"),
    ),
    "engine": (
        "\uE9D9",
        L("引擎与显存", "引擎與顯存", "Engine & Memory", "エンジンとメモリ"),
        L("主机配置档、流式与显存预算及端口专属运行时选项。", "主機設定檔、串流與顯存預算及連接埠專屬執行期選項。", "Console tier, streaming/VRAM budgets, and port runtime switches.", "コンソール設定、ストリーミング／VRAM 予算、ランタイム設定。"),
    ),
    "controls": (
        "\uE7FC",
        L("控制与界面", "控制與介面", "Controls & HUD", "操作と HUD"),
        L("键鼠与手柄输入模式、DualSense 特性、视野角度与性能浮层。", "鍵鼠與手把輸入模式、DualSense 特性、視野角度與效能浮層。", "Input modes, DualSense haptics/triggers/lightbar, FOV, and performance overlay.", "入力方式、DualSense 機能、視野角、パフォーマンス表示設定。"),
    ),
    "untested": (
        "\uE90F",
        L("进阶与实验画质", "進階與實驗畫質", "Advanced & Untested", "詳細・実験的画質"),
        L("光追结构、阴影、水体、体积雾、LOD 与贴图流式等深度引擎参数。", "光追結構、陰影、水體、體積霧、LOD 與貼圖串流等深度引擎參數。", "Deep engine overrides for ray tracing, shadows, water, volumetrics, LOD, and streaming.", "レイトレーシング、影、水面、ボリュメトリック、LOD などの詳細設定。"),
    ),
}


# These two curated Suspect controls are added during synchronization. Do not
# let a subsequent run replace VODKA's full gamma range or LARP's peak-nits
# choices with Suspect's short gamma list and numeric-only HDR control.
def shared_template(profile_id: str, option: dict) -> bool:
    return profile_id != "suspect" or option.get("key") not in {"gamma", "hdr_peak_nits"}


def build_template_pool(existing_profiles: list[dict]) -> dict[str, dict]:
    """Harvest verified 4-language option templates from existing audited profiles."""
    pool: dict[str, dict] = {}
    # Priority order: richest and newest audited profiles first
    order = ["suspect", "vodka-09", "vodka-08", "vodka-rdna", "larp-upstream", "vodka", "mandy", "larp-d", "victory-bogdy", "enginehook"]
    by_id = {p["id"]: p for p in existing_profiles}
    ordered = [by_id[i] for i in order if i in by_id] + [p for p in existing_profiles if p["id"] not in order]

    def register(opt: dict):
        if not isinstance(opt.get("label"), dict):
            return
        if not all(opt["label"].get(l) for l in LANGS):
            return
        for k in (opt.get("key"), opt.get("targetKey")):
            if k and k not in pool:
                pool[k] = opt

    for p in ordered:
        for pg in p.get("pages", []):
            for sec in pg.get("sections", []):
                for o in sec.get("options", []):
                    if shared_template(p["id"], o):
                        register(o)
        for ao in p.get("addOptions", []):
            register(ao.get("option", {}))
    return pool


def choice_label(key: str, val: str, existing_choices: list[dict] | None = None) -> dict[str, str]:
    s = str(val)
    # "0" and "1" are switches only in boolean domains.
    if s.isdigit() and key == "panel_opacity":
        return dict.fromkeys(LANGS, f"{s}%")
    if s.isdigit() and key == "haptics_gain":
        return dict.fromkeys(LANGS, f"{s} dB")
    if s in ("0", "1") and (key == "monitor" or key.startswith("texture_distance_")):
        return L(s, s, s, s)
    if key == "lang" and s.lower() in ("zh-cn", "zh-tw"):
        return copy.deepcopy(CHOICE_LABELS[s.lower()])
    if existing_choices:
        for ch in existing_choices:
            if str(ch.get("value", "")).lower() == s.lower() and isinstance(ch.get("label"), dict):
                if all(ch["label"].get(l) for l in LANGS):
                    return copy.deepcopy(ch["label"])
    low = s.lower()
    if low in CHOICE_LABELS:
        return copy.deepcopy(CHOICE_LABELS[low])
    # Multiplier / percentage / numeric / resolution / GB / dB / FPS / preset letter
    if re.fullmatch(r"\d+x\d+", s):
        return L(s, s, s, s)
    if re.fullmatch(r"[+-]?\d+(?:\.\d+)?%?", s) or re.fullmatch(r"\d+x", low):
        return L(s, s, s, s)
    if re.fullmatch(r"\d+(?:\.\d+)?\s*(?:gb|mb|mib|nits|fps|db)", low):
        return L(s.upper() if "gb" in low else s, s.upper() if "gb" in low else s, s.upper() if "gb" in low else s, s.upper() if "gb" in low else s)
    if re.fullmatch(r"[A-Za-z0-9+.\-/]+", s) and len(s) <= 8:
        # Preset codes like J/K/L/M/F/E/A/B or F1..F12
        return L(s, s, s, s)
    # Fallback humanized label
    pretty = s.replace("_", " ").replace("-", " ").title()
    return L(pretty, pretty, pretty, pretty)


def option_i18n(key: str, pool: dict[str, dict]) -> tuple[dict[str, str], dict[str, str], list[dict] | None]:
    lookup = KEY_ALIASES.get(key, key)
    if key in NEW_OPTION_I18N:
        lbl, desc = NEW_OPTION_I18N[key]
        existing_ch = pool[lookup].get("choices") if lookup in pool else None
        return copy.deepcopy(lbl), copy.deepcopy(desc), existing_ch
    if lookup in pool:
        tpl = pool[lookup]
        lbl = copy.deepcopy(tpl["label"])
        desc = copy.deepcopy(SHARED_DESCRIPTIONS.get(key) or tpl.get("description") or {})
        if lookup in JAPANESE_DESCRIPTIONS and " — " in desc.get("ja", ""):
            desc["ja"] = JAPANESE_DESCRIPTIONS[lookup]
        if not all(desc.get(l) for l in LANGS) or any(desc.get(l) == lbl.get(l) for l in LANGS):
            desc = L(
                f"控制游戏引擎中的「{lbl['zh-CN']}」渲染或运行参数。",
                f"控制遊戲引擎中的「{lbl['zh-Hant']}」渲染或執行參數。",
                f"Configures the {lbl['en']} engine setting.",
                f"エンジンの「{lbl['ja']}」設定を調整します。",
            )
        return lbl, desc, tpl.get("choices")
    if lookup in NEW_OPTION_I18N:
        lbl, desc = NEW_OPTION_I18N[lookup]
        return copy.deepcopy(lbl), copy.deepcopy(desc), None
    raise KeyError(f"Missing 4-language i18n entry for option key: {key!r}")


def make_select(
    key: str,
    values: list[str],
    default: str,
    target: str,
    target_key: str,
    pool: dict[str, dict],
    section: str = "",
    at_launch: bool = False,
    first_launch: bool = False,
    advanced: bool = False,
    cli_flag: str = "",
    depends_on: dict | None = None,
) -> dict:
    lbl, desc, existing_ch = option_i18n(key, pool)
    # Deduplicate preserving order
    seen: set[str] = set()
    uniq_vals: list[str] = []
    for v in values:
        sv = str(v)
        if sv not in seen:
            seen.add(sv)
            uniq_vals.append(sv)
    if default not in seen:
        uniq_vals.insert(0, default)
    opt: dict = {
        "key": key,
        "kind": "select",
        "label": lbl,
        "description": desc,
        "default": default,
        "choices": [{"value": v, "label": choice_label(key, v, existing_ch)} for v in uniq_vals],
        "target": target,
    }
    if section:
        opt["section"] = section
    if target == "cli":
        opt["cliFlag"] = cli_flag or f"--{key.replace('_', '-')}"
        opt["atLaunch"] = True
    else:
        opt["targetKey"] = target_key
        if at_launch:
            opt["atLaunch"] = True
    if first_launch:
        opt["firstLaunch"] = True
    if advanced:
        opt["advanced"] = True
    if depends_on:
        opt["dependsOn"] = depends_on
    return opt


def make_number(
    key: str,
    spec: dict,
    target: str,
    target_key: str,
    pool: dict[str, dict],
    section: str = "",
    at_launch: bool = False,
    advanced: bool = False,
    cli_flag: str = "",
) -> dict:
    lbl, desc, _ = option_i18n(key, pool)
    opt: dict = {
        "key": key,
        "kind": "number",
        "label": lbl,
        "description": desc,
        "default": "",
        "min": spec["min"],
        "max": spec["max"],
        "step": spec["step"],
        "nullable": spec.get("nullable", True),
        "target": target,
    }
    if spec.get("unit"):
        opt["unit"] = spec["unit"]
    if section:
        opt["section"] = section
    if target == "cli":
        opt["cliFlag"] = cli_flag
        opt["atLaunch"] = True
    else:
        opt["targetKey"] = target_key
        if at_launch:
            opt["atLaunch"] = True
    if advanced:
        opt["advanced"] = True
    return opt


def make_toggle(
    key: str,
    default: str,
    target: str,
    target_key: str,
    pool: dict[str, dict],
    true_val: str = "1",
    false_val: str = "0",
    at_launch: bool = True,
    first_launch: bool = False,
    advanced: bool = False,
    cli_args: list[str] | None = None,
    emit_when: str | None = None,
) -> dict:
    lbl, desc, _ = option_i18n(key, pool)
    opt: dict = {
        "key": key,
        "kind": "toggle",
        "label": lbl,
        "description": desc,
        "default": default,
        "target": target,
    }
    if target == "cli":
        opt["cliArgs"] = cli_args or []
        opt["emitWhen"] = emit_when or "truthy"
        opt["atLaunch"] = True
    else:
        opt["targetKey"] = target_key
        opt["envTrueValue"] = true_val
        opt["envFalseValue"] = false_val
        if emit_when:
            opt["emitWhen"] = emit_when
        if at_launch:
            opt["atLaunch"] = True
    if first_launch:
        opt["firstLaunch"] = True
    if advanced:
        opt["advanced"] = True
    return opt


def make_standard_cli_options(
    pool: dict[str, dict],
    include_lang: bool = True,
    include_budgets: bool = True,
    include_unimpl: bool = True,
    include_skip_intro_env: str | None = None,
) -> list[dict]:
    opts: list[dict] = [
        make_select(
            "console", ["series-x", "series-s"], "series-x",
            "cli", "", pool, cli_flag="--console", first_launch=True,
        ),
    ]
    if include_lang:
        opts.append(
            make_select(
                "lang", ["zh-CN", "zh-TW", "en", "ja", "de", "fr", "es", "ru", "auto"], "zh-CN",
                "cli", "", pool, cli_flag="--lang", first_launch=False,
            )
        )
    if include_budgets:
        opts.append(
            make_number(
                "streamBudget", {"min": 512, "max": 16384, "step": 256, "unit": "MiB", "nullable": True},
                "cli", "", pool, cli_flag="--stream-budget",
            )
        )
        opts.append(
            make_number(
                "cardBudget", {"min": 2048, "max": 32768, "step": 512, "unit": "MiB", "nullable": True},
                "cli", "", pool, cli_flag="--card-budget",
            )
        )
    if include_skip_intro_env:
        opts.append(
            make_toggle(
                "skipIntro", "false", "env", include_skip_intro_env, pool,
                true_val="1", false_val="0", at_launch=True,
            )
        )
    if include_unimpl:
        opts.append(
            make_select(
                "unimplemented", ["zero", "trap", "stub"], "zero",
                "cli", "", pool, cli_flag="--unimplemented", advanced=True,
            )
        )
    return opts


def classify_bucket(key: str, section: str, group: str) -> tuple[str, str]:
    """Assign an option to (page_id, section_id) for clean, readable WinUI 3 layout."""
    if section == "untested":
        if any(k in key for k in ("shadow", "gi", "global_illumination", "lighting", "reflection", "rt_", "bvh", "mirror", "ssro", "alpha_transmission", "subsurface", "timecycle", "ambient")):
            return "untested", "u-lighting"
        if any(k in key for k in ("water", "volumetric", "grass", "tree", "fur", "hair", "particle", "decal", "imposter", "deepsurface", "damage", "tessellation", "pom")):
            return "untested", "u-world"
        return "untested", "u-textures"
    if key.startswith("hdr_") or key in ("hdr", "clamp_hdr", "hdr_look"):
        return "display", "d-hdr"
    if key in ("resolution", "display_mode", "language", "frame_rate", "frame_cap", "sync_interval", "monitor", "stretch", "ultrawide_menus", "background_fps", "allow_tearing", "vsync", "even_pacing", "present_queue"):
        return "display", "d-screen"
    if any(k in key for k in ("upscal", "dlss", "fsr", "xess", "rr_", "ray_reconstruction", "beer_rr", "neural", "nr_", "path_tracing", "ray_tracing", "reflection", "title_denoisers", "gi_after_ultra", "sun_shadow_rays", "speckle_filter")):
        return "upscaling", "up-scaling"
    if any(k in key for k in ("frame_gen", "fg_", "mfg", "reflex", "anti_lag", "antilag", "frame_warp")):
        return "upscaling", "up-fg"
    if any(k in key for k in ("vram", "budget", "memory", "nvapi", "heap", "kept_mips", "texture_cache", "small_card", "console", "unimplemented", "skip", "intro", "bundle_", "rain_fix", "weather", "graphics", "coroq_cores", "coroq_ccd", "resizable_bar", "steadier_sound", "gpu_crash", "view_residency", "smart_trim")):
        return "engine", "e-runtime"
    if section in ("dualsense", "controls", "menu") or any(k in key for k in ("control", "prompt", "ds_", "pad_", "stick", "mouse", "invert", "sensitivity", "vehicle_camera", "vehicle_auto", "first_person", "fov", "hud_", "panel_", "overlay", "menu_", "f10_", "perf_", "key_icons", "true_keys", "flight_", "scroll_", "sprint_", "wheel_", "swap_face", "haptics", "advisor", "mixed_input", "keyboard")):
        if any(k in key for k in ("hud_", "panel_", "overlay", "menu_", "f10_", "perf_", "advisor")):
            return "controls", "c-hud"
        return "controls", "c-input"
    return "display", "d-postfx"


SECTION_TITLES: dict[str, tuple[dict[str, str], dict[str, str], bool, bool]] = {
    "d-screen": (L("基础显示与帧率", "基礎顯示與幀率", "Screen & Frame Rate", "画面とフレームレート"), L("分辨率、窗口模式、刷新同步与帧率上限。", "解析度、視窗模式、重新整理同步與幀率上限。", "Resolution, window mode, sync interval, and frame-rate cap.", "解像度、ウィンドウモード、同期とフレームレート上限。"), False, True),
    "d-postfx": (L("画质与后期效果", "畫質與後期效果", "Picture & Post-Processing", "画質とポストエフェクト"), L("纹理细节、抗锯齿、动态模糊、景深、暗角与曝光滤镜。", "紋理細節、抗鋸齒、動態模糊、景深、暗角與曝光濾鏡。", "Texture detail, AA, motion blur, depth of field, vignette, and color filters.", "テクスチャ詳細、AA、モーションブラー、被写界深度、露出とフィルタ。"), False, True),
    "d-hdr": (L("HDR 与 RenoDX 色调调校", "HDR 與 RenoDX 色調調校", "HDR & RenoDX Grading", "HDR と RenoDX 調整"), L("HDR 亮度、纸白与 RenoDX 色调映射精细参数（折叠按需展开）。", "HDR 亮度、紙白與 RenoDX 色調映射精細參數（摺疊按需展開）。", "HDR luminance, paper white, and RenoDX tone-mapping fine controls.", "HDR 輝度、ペーパーホワイト、RenoDX トーンマッピング詳細設定。"), True, False),
    "up-scaling": (L("超分辨率与光追降噪", "超解析度與光追降噪", "Super Resolution & RT Denoising", "超解像とレイトレデノイズ"), L("超分引擎、画质档位、锐化、光线重建与神经渲染设置。", "超分引擎、畫質檔位、銳化、光線重建與神經渲染設定。", "Upscaler backend, quality mode, sharpening, Ray Reconstruction, and neural rendering.", "アップスケーラー方式、品質、鮮明化、レイ再構築、ニューラル描画。"), False, True),
    "up-fg": (L("帧生成与低延迟", "幀生成與低延遲", "Frame Generation & Latency", "フレーム生成と低遅延"), L("多倍帧生成、帧生成后端、NVIDIA Reflex / Frame Warp 与 AMD Anti-Lag。", "多倍幀生成、幀生成後端、NVIDIA Reflex / Frame Warp 與 AMD Anti-Lag。", "Frame generation multiplier/backend, Reflex, Frame Warp, and Anti-Lag.", "フレーム生成倍率・方式、Reflex、Frame Warp、Anti-Lag 設定。"), False, True),
    "e-cli": (L("主机档位与显存预算", "主機檔位與顯存預算", "Console & Memory Budgets", "コンソールとメモリ予算"), L("模拟主机型号、流式/显卡预算及启动命令行开关。", "模擬主機型號、串流/顯卡預算及啟動命令列開關。", "Emulated console profile, streaming/VRAM budgets, and launch CLI switches.", "コンソールプロファイル、ストリーミング／VRAM 予算、起動オプション。"), False, True),
    "e-runtime": (L("运行时与兼容性开关", "執行期與相容性開關", "Runtime & Compatibility", "ランタイムと互換性"), L("显存优化、天气修复、硬件加速与诊断选项。", "顯存最佳化、天氣修復、硬體加速與診斷選項。", "Memory optimizations, weather/rain fixes, CVV, and diagnostics.", "メモリ最適化、天候修正、CVV、診断オプション。"), False, True),
    "c-input": (L("键鼠、手柄与视野", "鍵鼠、手把與視野", "Input, DualSense & Camera FOV", "入力・DualSense・視野角"), L("输入设备、按键图标、DualSense 触觉/扳机/灯条与各模式视野角度。", "輸入裝置、按鍵圖示、DualSense 觸覺/扳機/燈條與各模式視野角度。", "Input modes, button icons, DualSense haptics/triggers/lightbar, and FOV.", "入力モード、ボタン表示、DualSense 機能、カメラ視野角。"), False, True),
    "c-hud": (L("HUD 与 F9/F10 菜单外观", "HUD 與 F9/F10 選單外觀", "HUD & Overlay Appearance", "HUD とオーバーレイ外観"), L("超宽屏雷达定位、性能监控浮层与游戏内菜单视觉设置。", "超寬螢幕雷達定位、效能監控浮層與遊戲內選單視覺設定。", "Ultrawide HUD placement, F9 performance overlay, and F10 menu styling.", "ウルトラワイド HUD 配置、F9 パフォーマンス表示、F10 メニュー外観。"), False, True),
    "u-lighting": (L("光照、光追与阴影（实验）", "光照、光追與陰影（實驗）", "Lighting, Ray Tracing & Shadows", "ライティング・RT・影"), L("全局光照、BVH 结构、光追阴影与反射质量等引擎底层开关。", "全域光照、BVH 結構、光追陰影與反射品質等引擎底層開關。", "Global illumination, BVH, ray-traced shadows, and reflection quality.", "グローバルイルミネーション、BVH、光追シャドウ、反射品質。"), True, False),
    "u-world": (L("水体、体积雾与场景细节（实验）", "水體、體積霧與場景細節（實驗）", "Water, Volumetrics & World Detail", "水面・ボリュメトリック・世界詳細"), L("水体模拟、体积雾精度、植被、毛发、粒子与地形曲面细分。", "水體模擬、體積霧精度、植被、毛髮、粒子與地形曲面細分。", "Water simulation, volumetrics, foliage, hair/fur, particles, and tessellation.", "水面シミュレーション、ボリュメトリック、植生、毛髪、パーティクル。"), True, False),
    "u-textures": (L("纹理流式、LOD 与引擎特性（实验）", "紋理串流、LOD 與引擎特性（實驗）", "Texture Streaming, LOD & Engine", "テクスチャ・LOD・エンジン"), L("各类别纹理距离、角色/载具贴图上限、异步计算与 VRS。", "各類別紋理距離、角色/載具貼圖上限、非同步計算與 VRS。", "Per-category texture LOD scales, ped/vehicle caps, async compute, and VRS.", "カテゴリ別テクスチャ距離、人物・車両テクスチャ上限、非同期計算。"), True, False),
}


def assemble_pages(buckets: dict[tuple[str, str], list[dict]]) -> list[dict]:
    page_order = ["display", "upscaling", "engine", "controls", "untested"]
    sec_order_by_page = {
        "display": ["d-screen", "d-postfx", "d-hdr"],
        "upscaling": ["up-scaling", "up-fg"],
        "engine": ["e-cli", "e-runtime"],
        "controls": ["c-input", "c-hud"],
        "untested": ["u-lighting", "u-world", "u-textures"],
    }
    pages = []
    for pid in page_order:
        secs = []
        for sid in sec_order_by_page[pid]:
            opts = buckets.get((pid, sid))
            if not opts:
                continue
            stitle, sdesc, coll, exp = SECTION_TITLES[sid]
            sec_obj: dict = {
                "id": sid,
                "title": copy.deepcopy(stitle),
                "description": copy.deepcopy(sdesc),
                "options": opts,
            }
            if coll:
                sec_obj["collapsible"] = True
                sec_obj["defaultExpanded"] = exp
            secs.append(sec_obj)
        if not secs:
            continue
        icon, ptitle, pdesc = PAGE_META[pid]
        pg_obj: dict = {
            "id": pid,
            "iconGlyph": icon,
            "title": copy.deepcopy(ptitle),
            "description": copy.deepcopy(pdesc),
            "searchable": pid in ("display", "untested"),
            "firstLaunch": pid in ("display", "upscaling", "engine"),
            "sections": secs,
        }
        pages.append(pg_obj)
    return pages


def build_schema_profile(
    pid: str,
    repos: list[str],
    title: dict[str, str],
    desc: dict[str, str],
    badge: dict[str, str],
    data_layout: str,
    schema_path: Path,
    pool: dict[str, dict],
    skip_intro_env: str | None = None,
    include_lang_cli: bool = True,
) -> dict:
    """Build a complete 4-language profile straight from `<exe> settings-schema --json`."""
    schema = json.loads(schema_path.read_text(encoding="utf-8"))
    buckets: dict[tuple[str, str], list[dict]] = {}
    used_keys: set[str] = set()
    ini_sections: list[str] = []

    # Add CLI engine options first (console, lang, streamBudget, cardBudget, unimplemented)
    cli_opts = make_standard_cli_options(
        pool,
        include_lang=include_lang_cli,
        include_budgets=True,
        include_unimpl=True,
        include_skip_intro_env=skip_intro_env,
    )
    buckets[("engine", "e-cli")] = cli_opts
    for o in cli_opts:
        used_keys.add(o["key"])

    # Convert every verified schema setting
    for s in schema.get("settings", []):
        k = s["key"]
        if k in used_keys:
            continue
        ini = s.get("ini") or {}
        f = ini.get("file", "none")
        sec = ini.get("section", "")
        ini_key = ini.get("key") or k
        env = s.get("env")
        dom = s.get("domain") or {}
        vals = dom.get("values") if isinstance(dom, dict) else None
        raw_def = s.get("default")
        grp = s.get("group", "")
        tier = s.get("tier", "simple")
        when = s.get("when", "now")

        # Determine exact persistence target
        if f == "game_settings":
            target = "ini"
            target_key = ini_key
            if sec and sec not in ini_sections:
                ini_sections.append(sec)
        elif env:
            # ui/options entries backed by verified environment variable
            target = "env"
            target_key = env
            sec = ""
        else:
            # Skip live action buttons (file=none) or non-env ui/controls entries
            continue

        at_launch = (target == "env")
        first_launch = (k in ("resolution", "display_mode", "upscaler", "upscaler_mode", "frame_generation", "frame_generator", "frame_rate", "reflex", "texture_detail", "hdr_tonemap", "path_tracing"))
        advanced = (tier == "experimental" or sec == "untested")

        if k in NUMERIC_SPEC and target == "ini":
            opt = make_number(k, NUMERIC_SPEC[k], target, target_key, pool, section=sec, at_launch=at_launch, advanced=advanced)
        elif dom.get("kind") == "text" and k == "frame_cap":
            opt = make_select(
                k, ["off", "30", "40", "60", "90", "120", "144", "165", "240"], "off",
                target, target_key, pool, section=sec, at_launch=at_launch, advanced=False,
            )
        elif vals and len(vals) > 0:
            if k in CURATED_VALUES:
                use_vals = list(CURATED_VALUES[k])
                default_val = str(raw_def) if (raw_def is not None and str(raw_def) in use_vals) else use_vals[0]
            else:
                use_vals = [str(v) for v in vals]
                if raw_def is None and target == "ini":
                    default_val = "default"
                    if "default" not in use_vals:
                        use_vals = ["default"] + use_vals
                else:
                    default_val = str(raw_def) if raw_def is not None else use_vals[0]
            opt = make_select(
                k, use_vals, default_val, target, target_key, pool,
                section=sec, at_launch=at_launch, first_launch=first_launch, advanced=advanced,
            )
        else:
            continue

        page_id, sec_id = classify_bucket(k, sec, grp)
        buckets.setdefault((page_id, sec_id), []).append(opt)
        used_keys.add(k)

    # Ensure standard sections order
    for sname in ("picture", "untested"):
        if sname not in ini_sections:
            ini_sections.append(sname)

    return {
        "id": pid,
        "matchRepos": repos,
        "title": title,
        "description": desc,
        "badge": badge,
        "storage": {
            "dataLayout": data_layout,
            "titleId": "7952987A",
            "settingsIni": {
                "relativePath": "{titleId}\\settings.ini",
                "defaultKeyword": "default",
                "elideDefault": True,
                "delimiter": " = ",
                "sections": ini_sections,
            },
        },
        "pages": assemble_pages(buckets),
    }


def build_clancy_profile(catalog_tsv: Path, binary_envs: set[str], pool: dict[str, dict]) -> dict:
    """Build complete Clancy profile directly from `clancy.exe --lang zh-CN settings-catalog`."""
    buckets: dict[tuple[str, str], list[dict]] = {}
    used_keys: set[str] = set()

    cli_opts = make_standard_cli_options(pool, include_lang=True, include_budgets=True, include_unimpl=True, include_skip_intro_env="CLANCY_SKIP_INTRO" if "CLANCY_SKIP_INTRO" in binary_envs else None)
    buckets[("engine", "e-cli")] = cli_opts
    for o in cli_opts:
        used_keys.add(o["key"])

    # Parse Clancy TSV options + values
    entries = []
    cur = None
    for line in catalog_tsv.read_text(encoding="utf-8").splitlines():
        parts = line.split("\t")
        if not parts:
            continue
        if parts[0] == "option" and len(parts) >= 8:
            cur = {
                "store": parts[1],
                "section": "" if parts[2] == "-" else parts[2],
                "key": parts[3],
                "when": parts[4],
                "default": parts[5],
                "label_zh": parts[6],
                "desc_zh": parts[7],
                "vals": [],
            }
            entries.append(cur)
        elif parts[0] == "value" and cur is not None and len(parts) >= 3:
            cur["vals"].append(parts[1])

    # Verified CLANCY_* env map for store=="menu" options
    clancy_menu_env = {
        "output": "CLANCY_HDR",
        "display_mode": "CLANCY_DISPLAY_MODE",
        "controls": "CLANCY_CONTROLS",
        "prompts": "CLANCY_PROMPTS",
        "ds_triggers": "CLANCY_DS_TRIGGERS",
        "ds_haptics": "CLANCY_DS_HAPTICS",
        "ds_lightbar": "CLANCY_DS_LIGHTBAR",
        "ds_trigger_strength": "CLANCY_DS_TRIGGER_STRENGTH",
        "panel_color": "CLANCY_PANEL_COLOR",
        "panel_opacity": "CLANCY_PANEL_OPACITY",
        "panel_small_detail": "CLANCY_PANEL_SMALL_DETAIL",
        "stretch": "CLANCY_STRETCH",
        "haptics_gain": "CLANCY_HAPTICS_GAIN_DB",
    }

    ini_sections: list[str] = ["picture", "untested"]
    for e in entries:
        k = e["key"]
        if k in used_keys:
            continue
        store = e["store"]
        sec = e["section"]
        if store == "settings":
            target = "ini"
            target_key = k
            if sec and sec not in ini_sections:
                ini_sections.append(sec)
        elif store == "menu" and k in clancy_menu_env and clancy_menu_env[k] in binary_envs:
            target = "env"
            target_key = clancy_menu_env[k]
            sec = ""
        else:
            continue

        vals = e["vals"]
        if not vals:
            continue
        if k in CURATED_VALUES:
            vals = list(CURATED_VALUES[k])
        default_val = e["default"] if e["default"] in vals else vals[0]
        opt = make_select(
            k, vals, default_val, target, target_key, pool,
            section=sec,
            at_launch=(target == "env"),
            first_launch=(k in ("output", "display_mode", "resolution", "upscaler", "upscaler_mode", "frame_generation", "frame_generator", "frame_rate", "reflex", "dlss_rr", "fsr4_model")),
            advanced=(sec == "untested"),
        )
        page_id, sec_id = classify_bucket(k, sec, "")
        buckets.setdefault((page_id, sec_id), []).append(opt)
        used_keys.add(k)

    return {
        "id": "clancy",
        "matchRepos": ["ka1qux/clancy-larp"],
        "title": L("Clancy 专项配置", "Clancy 專項設定", "Clancy Settings", "Clancy 専用設定"),
        "description": L(
            "直接同步自 clancy.exe settings-catalog，覆盖显示、DLSS/FSR4/XeSS、光线重建、Reflex 2、四模式 FOV、DualSense 与全量画质微调。",
            "直接同步自 clancy.exe settings-catalog，涵蓋顯示、DLSS/FSR4/XeSS、光線重建、Reflex 2、四模式 FOV、DualSense 與全量畫質微調。",
            "Synced from clancy.exe settings-catalog covering Display, DLSS/FSR4/XeSS, Ray Reconstruction, Reflex 2, 4-mode FOV, DualSense, and full graphics tuning.",
            "clancy.exe settings-catalog に準拠し、表示・DLSS/FSR4/XeSS・レイ再構築・Reflex 2・FOV・DualSense と詳細画質を網羅します。",
        ),
        "badge": L("Clancy", "Clancy", "Clancy", "Clancy"),
        "storage": {
            "dataLayout": "direct",
            "titleId": "7952987A",
            "settingsIni": {
                "relativePath": "{titleId}\\settings.ini",
                "defaultKeyword": "default",
                "elideDefault": True,
                "delimiter": " = ",
                "sections": ini_sections,
            },
        },
        "pages": assemble_pages(buckets),
    }


def parse_settings_rs_keys(rs_path: Path) -> list[tuple[str, str, list[str]]]:
    """Extract (key, section, values) from upstream `settings.rs` where possible, falling back to safe defaults."""
    txt = rs_path.read_text(encoding="utf-8")
    # Match Setting:: / Field descriptors or known key literals in settings.rs
    found: list[tuple[str, str, list[str]]] = []
    seen: set[str] = set()
    # Look for `key: "xxx"` or `"xxx" =>`
    for m in re.finditer(r'(?:key:\s*"([a-z][a-z0-9_]+)"|"([a-z][a-z0-9_]+)"\s*=>)', txt):
        k = m.group(1) or m.group(2)
        if k in seen or k in ("default", "picture", "untested", "true", "false", "on", "off", "auto", "low", "medium", "high", "ultra", "none"):
            continue
        seen.add(k)
        # Heuristic section: check nearby text for Untested vs Picture
        ctx = txt[max(0, m.start() - 120):min(len(txt), m.end() + 260)]
        sec = "untested" if ("Untested" in ctx or "untested" in ctx) else "picture"
        found.append((k, sec, []))
    return found


def build_ini_port_from_reference(
    pid: str,
    repos: list[str],
    title: dict[str, str],
    desc: dict[str, str],
    badge: dict[str, str],
    data_layout: str,
    env_prefix: str,
    binary_envs: set[str],
    rs_keys: list[tuple[str, str, list[str]]],
    reference_opt_map: dict[str, dict],
    pool: dict[str, dict],
    cli_opts: list[dict],
    extra_env_opts: list[dict] | None = None,
) -> dict:
    """Build a complete INI + ENV + CLI profile verified against engine settings.rs & binary env vars."""
    buckets: dict[tuple[str, str], list[dict]] = {}
    used_keys: set[str] = set()
    if cli_opts:
        buckets[("engine", "e-cli")] = list(cli_opts)
        for o in cli_opts:
            used_keys.add(o["key"])

    if extra_env_opts:
        for o in extra_env_opts:
            if o["key"] in used_keys:
                continue
            pg, sc = classify_bucket(o["key"], "", "")
            buckets.setdefault((pg, sc), []).append(o)
            used_keys.add(o["key"])

    # Standard value choices for well-known keys if not in reference_opt_map
    fallback_choices: dict[str, tuple[list[str], str]] = {
        "language": (["default", "zh-CN", "zh-TW", "en", "ja", "de", "fr", "es", "ru", "auto"], "default"),
        "resolution": (STD_RESOLUTIONS, "default"),
        "display_mode": (["default", "windowed", "borderless"], "default"),
        "hdr": (["default", "off", "on"], "default"),
        "hdr_peak_nits": (["default", "400", "600", "800", "1000", "1500", "2000", "4000"], "default"),
        "hdr_paper_white": (["default", "100", "150", "200", "250", "300", "400"], "default"),
        "hdr_peak_brightness": (["default", "400", "600", "800", "1000", "1500", "2000", "4000"], "default"),
        "hdr_black_level": (["default", "0.0", "0.005", "0.01", "0.05"], "default"),
        "hdr_brightness": (["default", "0.5", "0.75", "1.0", "1.25", "1.5"], "default"),
        "hdr_ui_nits": (["default", "100", "150", "200", "250", "300", "400"], "default"),
        "frame_rate": (STD_FRAMERATES, "default"),
        "upscaler": (["default", "off", "dlss", "fsr", "xess", "dittosr"], "default"),
        "upscaler_mode": (["default", "native", "ultra quality", "quality", "balanced", "performance", "ultra performance"], "default"),
        "upscaler_sharpening": (["default", "off", "0.25", "0.5", "0.75", "1.0"], "default"),
        "upscaler_sharpener": (["default", "off", "nis", "cas", "rcas"], "default"),
        "rr_mode": (["default", "off", "on", "raw", "sharp"], "default"),
        "rr_preset": (["default", "D", "E", "F"], "default"),
        "ray_reconstruction": (["default", "off", "on"], "default"),
        "beer_rr": (["default", "off", "on"], "default"),
        "neural_rendering": (["default", "off", "on"], "default"),
        "neural_rendering_scale": (["default", "0.25", "0.5", "0.75", "1.0"], "default"),
        "nr_preset": (["default", "auto", "A", "B"], "default"),
        "frame_generation": (["default", "off", "2x", "3x", "4x", "5x", "6x"], "default"),
        "frame_generator": (["default", "dlss", "fsr", "xess", "mvfg", "ditto"], "default"),
        "reflex": (["default", "off", "on", "boost"], "default"),
        "frame_warp": (["default", "off", "on"], "default"),
        "frame_warp_reach": (["default", "1.0", "1.5", "1.9", "2.5", "3.0", "4.0"], "default"),
        "texture_detail": (["default", "full", "1 level down", "2 levels down"], "default"),
        "exposure": (["default", "-1.0", "-0.5", "-0.25", "0.0", "+0.25", "+0.5", "+1.0"], "default"),
        "nvapi_cvv": (["default", "off", "on"], "default"),
        "first_person": (["default", "off", "on"], "default"),
        "draw_scale": (["default", "0.5", "0.75", "1.0", "1.25", "1.5"], "default"),
        "crowd_density": (["default", "0.25", "0.5", "0.75", "1.0", "1.25", "1.5"], "default"),
        "traffic_density": (["default", "0.25", "0.5", "0.75", "1.0", "1.25", "1.5"], "default"),
        "draw_distance": (["default", "0.5", "0.75", "1.0", "1.25", "1.5", "2.0"], "default"),
        "hud_placement": (["default", "edges", "centered"], "default"),
        "hud_scale": (["default", "0.75", "0.85", "1.0", "1.15", "1.25"], "default"),
        "taa": (["default", "0", "1", "2"], "default"),
        "motion_blur": (["default", "off", "on"], "default"),
        "motion_blur_limit": (["default", "4", "8", "12", "16", "24", "32"], "default"),
        "motion_blur_scale": (["default", "0.25", "0.5", "0.75", "1", "1.5", "2"], "default"),
        "gamma": (["default", "10", "12", "14", "15", "16", "18", "20"], "default"),
        "sync_interval": (["default", "1", "2", "3", "4"], "default"),
        "scaling_mode": (["default", "0.5", "0.667", "0.75", "0.85", "1.0"], "default"),
    }

    ini_sections: list[str] = ["picture", "untested"]
    for k, sec, _ in rs_keys:
        if k in used_keys:
            continue
        # Only emit keys that have verified i18n (either in existing pool or NEW_OPTION_I18N)
        alias = KEY_ALIASES.get(k, k)
        if k not in NEW_OPTION_I18N and alias not in pool and alias not in NEW_OPTION_I18N:
            continue

        if k in NUMERIC_SPEC:
            opt = make_number(k, NUMERIC_SPEC[k], "ini", k, pool, section=sec, advanced=(sec == "untested"))
        elif k in reference_opt_map and reference_opt_map[k].get("choices"):
            ref = reference_opt_map[k]
            vals = [str(c["value"]) for c in ref["choices"]]
            dval = str(ref.get("default", vals[0]))
            opt = make_select(
                k, vals, dval, "ini", k, pool, section=sec,
                first_launch=(k in ("resolution", "display_mode", "hdr", "upscaler", "upscaler_mode", "frame_generation", "frame_generator", "frame_rate", "reflex", "texture_detail")),
                advanced=(sec == "untested"),
            )
        elif alias in pool and pool[alias].get("choices"):
            ref = pool[alias]
            vals = [str(c["value"]) for c in ref["choices"]]
            dval = str(ref.get("default", vals[0]))
            opt = make_select(
                k, vals, dval, "ini", k, pool, section=sec,
                first_launch=(k in ("resolution", "display_mode", "hdr", "upscaler", "upscaler_mode", "frame_generation", "frame_generator", "frame_rate", "reflex", "texture_detail")),
                advanced=(sec == "untested"),
            )
        elif k in fallback_choices:
            vals, dval = fallback_choices[k]
            opt = make_select(
                k, vals, dval, "ini", k, pool, section=sec,
                first_launch=(k in ("resolution", "display_mode", "hdr", "upscaler", "upscaler_mode", "frame_generation", "frame_generator", "frame_rate", "reflex", "texture_detail")),
                advanced=(sec == "untested"),
            )
        elif k in CURATED_VALUES:
            vals = list(CURATED_VALUES[k])
            opt = make_select(k, vals, vals[0], "ini", k, pool, section=sec, advanced=(sec == "untested"))
        else:
            continue

        if sec and sec not in ini_sections:
            ini_sections.append(sec)
        pg, sc = classify_bucket(k, sec, "")
        buckets.setdefault((pg, sc), []).append(opt)
        used_keys.add(k)

    return {
        "id": pid,
        "matchRepos": repos,
        "title": title,
        "description": desc,
        "badge": badge,
        "storage": {
            "dataLayout": data_layout,
            "titleId": "7952987A",
            "settingsIni": {
                "relativePath": "{titleId}\\settings.ini",
                "defaultKeyword": "default",
                "elideDefault": True,
                "delimiter": " = ",
                "sections": ini_sections,
            },
        },
        "pages": assemble_pages(buckets),
    }


def build_coroq_profile(binary_envs: set[str], pool: dict[str, dict]) -> dict:
    """Build Coroq ENV+CLI profile using strictly binary-verified COROQ_* variables (works on 2.0.0.2 today!)."""
    buckets: dict[tuple[str, str], list[dict]] = {}
    buckets[("engine", "e-cli")] = make_standard_cli_options(pool, include_lang=False, include_budgets=True, include_unimpl=True)

    def add_env_select(key, env, vals, default, first=False, adv=False):
        if env not in binary_envs:
            return
        opt = make_select(key, vals, default, "env", env, pool, at_launch=True, first_launch=first, advanced=adv)
        pg, sc = classify_bucket(key, "", "")
        buckets.setdefault((pg, sc), []).append(opt)

    def add_env_toggle(key, env, default="false", first=False, adv=False):
        if env not in binary_envs:
            return
        opt = make_toggle(key, default, "env", env, pool, true_val="1", false_val="0", at_launch=True, first_launch=first, advanced=adv)
        pg, sc = classify_bucket(key, "", "")
        buckets.setdefault((pg, sc), []).append(opt)

    # Display & Picture
    add_env_select("language", "COROQ_LANGUAGE", ["default", "zh-CN", "en", "fr", "de", "es", "it", "pt-BR", "ru", "pl"], "default", first=True)
    add_env_select("frame_rate", "COROQ_FRAME_RATE", STD_FRAMERATES, "default", first=True)
    add_env_select("texture_detail", "COROQ_TEXTURE_DETAIL", ["default", "full", "1 level down", "2 levels down"], "default", first=True)
    add_env_select("hdr_look", "COROQ_HDR_LOOK", ["default", "original", "soft", "contrast"], "default")

    # Upscaling & Ray Tracing
    add_env_select("upscaler", "COROQ_UPSCALER", ["default", "off", "dlss", "fsr", "xess"], "default", first=True)
    add_env_select("upscaler_mode", "COROQ_UPSCALER_SCALE", ["default", "native", "ultra_quality", "quality", "balanced", "performance", "ultra_performance"], "default", first=True)
    add_env_select("fsr_version", "COROQ_FSR_VERSION", ["default", "auto", "fsr4", "fsr4_light", "fsr31"], "default")
    add_env_select("dlss_model", "COROQ_DLSS_PRESET", ["default", "J", "K", "L", "M", "E"], "default")
    add_env_toggle("ray_reconstruction", "COROQ_DLSS_RR", first=True)
    add_env_toggle("beer_rr", "COROQ_RR_BEER", first=False)
    add_env_toggle("speckle_filter", "COROQ_RR_BEER_AVERAGE")
    add_env_toggle("fsr_ray_regen", "COROQ_FSR_RR")
    add_env_toggle("coroq_dlss_int8", "COROQ_DLSS_INT8")
    add_env_toggle("neural_rendering", "COROQ_DLSS_NR", adv=True)
    add_env_toggle("coroq_gi_hold", "COROQ_GI_HOLD")
    add_env_toggle("coroq_rt_ultra", "COROQ_RT_ULTRA", adv=True)
    add_env_toggle("full_reflections", "COROQ_RT_SPECULAR_FULL", adv=True)

    # Frame Generation & Latency
    add_env_select("reflex", "COROQ_REFLEX", ["default", "off", "on", "boost"], "default", first=True)
    add_env_toggle("frame_warp", "COROQ_FRAME_WARP")
    add_env_toggle("coroq_fg_auto", "COROQ_FG_AUTO")
    add_env_toggle("coroq_menu_fg_pause", "COROQ_MENU_FG_PAUSE")
    add_env_toggle("mfg_unlocker", "COROQ_MFG_UNLOCKER", adv=True)
    add_env_toggle("coroq_xefg_mfg", "COROQ_XEFG_MFG", adv=True)

    # Runtime & CPU
    add_env_toggle("skipIntro", "COROQ_SKIP_INTRO")
    add_env_select("coroq_cores", "COROQ_CORES", ["default", "fastest", "console", "free", "auto", "no-lpe"], "default", adv=True)
    add_env_select("coroq_ccd", "COROQ_CORES_CCD", ["default", "off", "together", "split"], "default", adv=True)

    return {
        "id": "coroq",
        "matchRepos": ["EternalEXE/coroq"],
        "title": L("Coroq 专项配置", "Coroq 專項設定", "Coroq Settings", "Coroq 専用設定"),
        "description": L(
            "覆盖 Coroq 实机核验的 COROQ_* 画面、DLSS/FSR4/XeSS、锐利反射光线重建、室内稳光、DLSS 5、Frame Warp、帧生成与 CPU 核调度参数。",
            "涵蓋 Coroq 實機核驗的 COROQ_* 畫面、DLSS/FSR4/XeSS、銳利反射光線重建、室內穩光、DLSS 5、Frame Warp、幀生成與 CPU 核排程參數。",
            "Covers binary-verified COROQ_* display, DLSS/FSR4/XeSS, sharp RR reflections, GI Hold, DLSS 5, Frame Warp, frame generation, and CPU affinity controls.",
            "実機検証済みの COROQ_* 画質・超解像・シャープ RR 反射・間接光ホールド・DLSS 5・Frame Warp・CPU スレッド配置を網羅します。",
        ),
        "badge": L("Coroq", "Coroq", "Coroq", "Coroq"),
        "storage": {
            "dataLayout": "direct",
            "titleId": "7952987A",
        },
        "pages": assemble_pages(buckets),
    }


def build_vodka_continued_profile(pool: dict[str, dict]) -> dict:
    """Extends vodka-09 with verified Vodka Continued 1.1.5 / 0.10.1 INI + ENV additions."""
    add_opts: list[dict] = []

    def add_ini(page_id: str, sec_id: str, key: str, vals: list[str], default: str, section: str = "picture", adv: bool = False):
        add_opts.append({
            "pageId": page_id,
            "sectionId": sec_id,
            "option": make_select(key, vals, default, "ini", key, pool, section=section, advanced=adv),
        })

    def add_env_toggle(page_id: str, sec_id: str, key: str, env: str, default: str = "false", adv: bool = False):
        add_opts.append({
            "pageId": page_id,
            "sectionId": sec_id,
            "option": make_toggle(key, default, "env", env, pool, true_val="1", false_val="0", at_launch=True, advanced=adv),
        })

    # Exact verified pageId/sectionId in vodka-08 / vodka-09
    add_ini("graphics", "visual-effects", "raw_reflections", ["default", "off", "on"], "default")
    add_ini("graphics", "visual-effects", "full_reflections", ["default", "off", "on"], "default", adv=True)
    add_ini("upscaling", "frame-generation", "anti_lag", ["default", "off", "on"], "default")
    add_ini("graphics", "visual-effects", "texture_sharpness", ["default", "off", "soft", "sharp"], "default")
    add_ini("graphics", "visual-effects", "anisotropic_filtering", ["default", "auto", "2x", "4x", "8x", "16x"], "default")
    add_ini("graphics", "visual-effects", "shadow_smoothing", ["default", "off", "on"], "default")
    add_ini("engine", "dualsense", "left_stick_sensitivity", ["default", "50%", "75%", "100%", "125%", "150%", "200%"], "default")
    add_ini("engine", "dualsense", "left_stick_curve", ["default", "linear", "quadratic"], "default")
    add_ini("engine", "dualsense", "right_stick_sensitivity", ["default", "50%", "75%", "100%", "125%", "150%", "200%"], "default")
    add_ini("engine", "dualsense", "right_stick_curve", ["default", "linear", "quadratic"], "default")
    add_ini("engine", "dualsense", "controller_light_bar", ["default", "dynamic", "off", "blue", "red", "white", "amber", "magenta"], "default")
    add_ini("graphics", "game-overlay", "perf_overlay", ["default", "off", "small", "medium", "large"], "default")
    add_env_toggle("untested", "lighting-global-illumination", "vodka_pt_full", "VODKA_PT_FULL", adv=True)
    add_env_toggle("engine", "engine-memory", "resizable_bar", "LARP_RESIZABLE_BAR", adv=True)
    add_env_toggle("engine", "engine-memory", "steadier_sound", "LARP_STEADIER_SOUND")
    add_env_toggle("engine", "engine-memory", "gpu_crash_diag", "LARP_D3D12_DRED", adv=True)

    return {
        "id": "vodka-continued",
        "extends": "vodka-09",
        "matchRepos": ["ClemEsBot1/vodka-continued", "cgz12345/larp-nomesh-patch"],
        "title": L("Vodka Continued / Legacy 专项配置", "Vodka Continued / Legacy 專項設定", "Vodka Continued / Legacy Settings", "Vodka Continued / Legacy 専用設定"),
        "description": L(
            "基于 VODKA 0.9 完整扩展，补齐 Vodka Continued 1.1.x 与 Vodka Legacy 0.10.x 新增的路径追踪、原始/全分辨率反射、Anti-Lag、各向异性过滤、摇杆曲线与手柄灯条。",
            "基於 VODKA 0.9 完整擴展，補齊 Vodka Continued 1.1.x 與 Vodka Legacy 0.10.x 新增的路徑追蹤、原始/全解析度反射、Anti-Lag、各向異性過濾、搖桿曲線與手把燈條。",
            "Extends VODKA 0.9 with Vodka Continued 1.1.x and Vodka Legacy 0.10.x path tracing, raw/full reflections, Anti-Lag, anisotropic filtering, stick curves, and lightbar controls.",
            "VODKA 0.9 を拡張し、パストレーシング・生反射・Anti-Lag・異方性フィルタ・スティックカーブ・ライトバー設定を追加します。",
        ),
        "badge": L("Vodka 1.1", "Vodka 1.1", "Vodka 1.1", "Vodka 1.1"),
        "addOptions": add_opts,
    }


def append_if_missing(profile: dict, page_id: str, sec_id: str, opt: dict):
    existing = {o["key"] for pg in profile.get("pages", []) for s in pg.get("sections", []) for o in s.get("options", [])}
    if opt["key"] in existing:
        return
    for pg in profile.get("pages", []):
        if pg["id"] == page_id:
            for s in pg.get("sections", []):
                if s["id"] == sec_id:
                    s["options"].append(opt)
                    return
            # Create section on this page
            stitle, sdesc, coll, exp = SECTION_TITLES.get(sec_id, (L("扩展选项", "擴充選項", "Additional Options", "追加設定"), L("本版本新增的画面与引擎选项。", "本版本新增的畫面與引擎選項。", "Additional verified options for this port.", "このポート向けの追加検証済み設定。"), False, True))
            sec_obj = {"id": sec_id, "title": copy.deepcopy(stitle), "description": copy.deepcopy(sdesc), "options": [opt]}
            if coll:
                sec_obj["collapsible"] = True
                sec_obj["defaultExpanded"] = exp
            pg["sections"].append(sec_obj)
            return
    # Fallback: add to first matching or new page
    icon, ptitle, pdesc = PAGE_META.get(page_id, PAGE_META["engine"])
    stitle, sdesc, coll, exp = SECTION_TITLES.get(sec_id, SECTION_TITLES["e-runtime"])
    sec_obj = {"id": sec_id, "title": copy.deepcopy(stitle), "description": copy.deepcopy(sdesc), "options": [opt]}
    if coll:
        sec_obj["collapsible"] = True
        sec_obj["defaultExpanded"] = exp
    profile.setdefault("pages", []).append({
        "id": page_id,
        "iconGlyph": icon,
        "title": copy.deepcopy(ptitle),
        "description": copy.deepcopy(pdesc),
        "firstLaunch": False,
        "sections": [sec_obj],
    })


def refresh_generated_help(profiles: list[dict]):
    """Repair stale generated copy without changing any existing option's domain."""
    for profile in profiles:
        pid = profile["id"]
        if pid not in {"suspect", "larp-upstream", "victory-bogdy", "enginehook"}:
            continue
        for page in profile.get("pages", []):
            for section in page["sections"]:
                for option in section["options"]:
                    key = option["key"]
                    desc = option.get("description", {})
                    if pid != "suspect" and key in SHARED_DESCRIPTIONS and "suspect" in desc.get("en", "").lower():
                        option["description"] = copy.deepcopy(SHARED_DESCRIPTIONS[key])
                    if (pid == "suspect" or key in {"ray_reconstruction", "crowd_density", "traffic_density"}):
                        if key in JAPANESE_DESCRIPTIONS and " — " in desc.get("ja", ""):
                            desc["ja"] = JAPANESE_DESCRIPTIONS[key]
                    if pid == "larp-upstream" and key == "monitor":
                        for choice in option.get("choices", []):
                            if choice["value"] == "1":
                                choice["label"] = choice_label(key, "1")


def upgrade_existing_profiles(profiles: list[dict], schemas_dir: Path, pool: dict[str, dict]):
    by_id = {p["id"]: p for p in profiles}

    # 1. Suspect: add verified missing keys from suspect-classic.exe settings-schema --json (preserving all 72 existing!)
    if "suspect" in by_id and (schemas_dir / "DKSus17_Suspect__settings_schema.json").exists():
        sp = by_id["suspect"]
        sch = json.loads((schemas_dir / "DKSus17_Suspect__settings_schema.json").read_text(encoding="utf-8"))
        existing = {o["key"] for pg in sp["pages"] for s in pg["sections"] for o in s["options"]}
        existing_tk = {(o.get("section", ""), o.get("targetKey", "")) for pg in sp["pages"] for s in pg["sections"] for o in s["options"] if o.get("target") == "ini"}
        for s in sch.get("settings", []):
            k = s["key"]
            ini = s.get("ini") or {}
            if ini.get("file") != "game_settings":
                continue
            sec = ini.get("section", "picture")
            ik = ini.get("key") or k
            if k in existing or (sec, ik) in existing_tk:
                continue
            if k not in NEW_OPTION_I18N and KEY_ALIASES.get(k, k) not in pool:
                continue
            dom = s.get("domain") or {}
            vals = dom.get("values") if isinstance(dom, dict) else None
            if k in NUMERIC_SPEC:
                opt = make_number(k, NUMERIC_SPEC[k], "ini", ik, pool, section=sec, advanced=(sec == "untested"))
            elif vals:
                use_vals = list(CURATED_VALUES[k]) if k in CURATED_VALUES else [str(v) for v in vals]
                if "default" not in use_vals and s.get("default") is None:
                    use_vals = ["default"] + use_vals
                dval = str(s["default"]) if (s.get("default") is not None and str(s["default"]) in use_vals) else use_vals[0]
                opt = make_select(k, use_vals, dval, "ini", ik, pool, section=sec, advanced=(sec == "untested"))
            else:
                continue
            if k.startswith("hdr_"):
                append_if_missing(sp, "display", "d-hdr", opt)
            elif k == "first_person_fov":
                append_if_missing(sp, "controls", "input", opt)
            elif sec == "untested":
                pg_t, sc_t = classify_bucket(k, "untested", "")
                target_sec = "lighting_rt" if sc_t == "u-lighting" else ("world_water" if sc_t == "u-world" else "u-textures")
                append_if_missing(sp, "untested", target_sec, opt)
            else:
                append_if_missing(sp, "display", "postfx", opt)
            existing.add(k)
            existing_tk.add((sec, ik))

    # 2. larp-upstream: add 12 missing verified v1.4.2/v1.4.3 INI keys + 3 official launcher env vars
    if "larp-upstream" in by_id:
        lu = by_id["larp-upstream"]
        # Discover first page/section ids
        p0 = lu["pages"][0]["id"]
        s0 = lu["pages"][0]["sections"][0]["id"]
        p_up = lu["pages"][1]["id"] if len(lu["pages"]) > 1 else p0
        s_up = lu["pages"][1]["sections"][0]["id"] if len(lu["pages"]) > 1 else s0
        p_ctrl = next((pg["id"] for pg in lu["pages"] if "control" in pg["id"] or "input" in pg["id"]), p0)
        s_ctrl = next((pg["sections"][0]["id"] for pg in lu["pages"] if pg["id"] == p_ctrl), s0)

        for k, vals, dval, pid, sid in [
            ("background_fps", ["default", "off", "15", "20", "30", "60"], "default", p0, s0),
            ("shadow_sharpness", ["default", "low", "medium", "high"], "default", p0, s0),
            ("upscaler_stabilise", ["default", "off", "on"], "default", p_up, s_up),
            ("ray_reconstruction", ["default", "off", "on"], "default", p_up, s_up),
            ("antilag2", ["default", "off", "on"], "default", p_up, s_up),
            ("draw_scale", ["default", "0.5", "0.75", "1.0", "1.25", "1.5"], "default", p0, s0),
            ("small_card", ["default", "off", "on"], "default", p0, s0),
            ("first_person_on_foot", ["default", "off", "on"], "default", p_ctrl, s_ctrl),
            ("first_person_vehicle", ["default", "off", "on"], "default", p_ctrl, s_ctrl),
            ("screen_gradient", ["default", "off", "on"], "default", p0, s0),
            ("color_filter", ["default", "off", "25%", "50%", "75%", "100%"], "default", p0, s0),
            ("weather_rain_sky", ["default", "off", "on"], "default", p0, s0),
        ]:
            append_if_missing(lu, pid, sid, make_select(k, vals, dval, "ini", k, pool, section="picture"))
        append_if_missing(lu, p0, s0, make_toggle("allow_tearing", "false", "env", "LARP_TEARING", pool))
        append_if_missing(lu, p0, s0, make_select("monitor", ["default", "main", "1", "2", "3"], "default", "env", "LARP_START_MONITOR", pool, at_launch=True))
        append_if_missing(lu, p0, s0, make_select("depth_of_field", ["default", "on", "off"], "default", "env", "LARP_DEPTH_OF_FIELD", pool, at_launch=True))
        # Preserve the ten-color option and its saved key. An earlier generated
        # profile also exposed the same variable as a second, six-color control.
        sections = [s for pg in lu["pages"] for s in pg["sections"]]

        def writes_panel_color(o: dict, key: str) -> bool:
            return (o.get("key") == key and o.get("target") == "env"
                    and o.get("targetKey") == "LARP_PANEL_COLOR")

        if any(writes_panel_color(o, "extra_panel_color") for s in sections for o in s["options"]):
            for s in sections:
                s["options"] = [o for o in s["options"] if not writes_panel_color(o, "panel_color")]

    # 3. vodka-rdna: add 7 missing AMD/universal INI keys + 3 verified vodka-launcher.exe env vars
    if "vodka-rdna" in by_id:
        vr = by_id["vodka-rdna"]
        p_pic = next((pg["id"] for pg in vr["pages"] if "picture" in pg["id"] or "display" in pg["id"]), vr["pages"][0]["id"])
        s_pic = next((pg["sections"][0]["id"] for pg in vr["pages"] if pg["id"] == p_pic), vr["pages"][0]["sections"][0]["id"])
        p_ctrl = next((pg["id"] for pg in vr["pages"] if "control" in pg["id"]), p_pic)
        s_ctrl = next((pg["sections"][0]["id"] for pg in vr["pages"] if pg["id"] == p_ctrl), s_pic)
        p_lnch = vr["pages"][0]["id"]
        s_lnch = vr["pages"][0]["sections"][0]["id"]
        for k, vals, pid, sid in [
            ("raw_reflections", ["default", "off", "on"], p_pic, s_pic),
            ("rain_fix", ["default", "off", "on"], p_pic, s_pic),
            ("swap_face_buttons", ["default", "off", "on"], p_ctrl, s_ctrl),
            ("left_stick_sensitivity", ["default", "50%", "75%", "100%", "125%", "150%", "200%"], p_ctrl, s_ctrl),
            ("left_stick_curve", ["default", "linear", "quadratic"], p_ctrl, s_ctrl),
            ("right_stick_sensitivity", ["default", "50%", "75%", "100%", "125%", "150%", "200%"], p_ctrl, s_ctrl),
            ("right_stick_curve", ["default", "linear", "quadratic"], p_ctrl, s_ctrl),
        ]:
            append_if_missing(vr, pid, sid, make_select(k, vals, "default", "ini", k, pool, section="picture"))
        append_if_missing(vr, p_lnch, s_lnch, make_toggle("view_residency", "false", "env", "LARP_VIEW_RESIDENCY", pool, advanced=True))
        append_if_missing(vr, p_lnch, s_lnch, make_toggle("smart_trim", "false", "env", "LARP_SMART_TRIM", pool, advanced=True))
        append_if_missing(vr, p_ctrl, s_ctrl, make_toggle("mouse_raw_thread", "false", "env", "LARP_MOUSE_RAW_THREAD", pool))

    # 4. victory-bogdy: expand with verified 3.2.0 DELUXE Darner-Native settings.ini keys + BOGDY_* env
    if "victory-bogdy" in by_id:
        vb = by_id["victory-bogdy"]
        p0 = vb["pages"][0]["id"]
        s0 = vb["pages"][0]["sections"][0]["id"]
        if "untested" not in vb["storage"]["settingsIni"]["sections"]:
            vb["storage"]["settingsIni"]["sections"].append("untested")
        for k, vals, sec in [
            ("display_mode", ["default", "windowed", "borderless"], "picture"),
            ("language", ["default", "zh-CN", "zh-TW", "en", "ja", "de", "fr", "es", "ru", "auto"], "picture"),
            ("hdr", ["default", "off", "on"], "picture"),
            ("hdr_paper_white", ["default", "100", "150", "200", "250", "300", "400"], "picture"),
            ("exposure", ["default", "-1.0", "-0.5", "-0.25", "0.0", "+0.25", "+0.5", "+1.0"], "picture"),
            ("ray_reconstruction", ["default", "off", "on"], "picture"),
            ("frame_warp", ["default", "off", "on"], "picture"),
            ("nvapi_cvv", ["default", "off", "on"], "picture"),
            ("first_person", ["default", "off", "on"], "picture"),
            ("crowd_density", ["default", "0.25", "0.5", "0.75", "1.0", "1.25", "1.5"], "picture"),
            ("traffic_density", ["default", "0.25", "0.5", "0.75", "1.0", "1.25", "1.5"], "picture"),
            ("draw_distance", ["default", "0.5", "0.75", "1.0", "1.25", "1.5", "2.0"], "picture"),
            ("taa", ["default", "0", "1", "2"], "picture"),
            ("motion_blur", ["default", "off", "on"], "picture"),
            ("global_illumination_quality", ["default", "low", "medium", "high", "ultra"], "untested"),
            ("directional_shadow_quality", ["default", "low", "medium", "high", "ultra"], "untested"),
            ("local_shadow_quality", ["default", "low", "medium", "high", "ultra"], "untested"),
            ("reflection_quality", ["default", "low", "medium", "high", "ultra"], "untested"),
            ("volumetrics_quality", ["default", "low", "medium", "high", "ultra"], "untested"),
            ("lod_scale", ["default", "0.5", "0.75", "1.0", "1.5", "2.0"], "untested"),
        ]:
            opt = make_select(k, vals, "default", "ini", k, pool, section=sec, advanced=(sec == "untested"))
            target_pg = "untested" if sec == "untested" else p0
            target_sc = "u-lighting" if sec == "untested" else s0
            append_if_missing(vb, target_pg, target_sc, opt)

    # 5. enginehook: preserve exact 23 INI keys & 200 GB description; add official 3.3/3.4 ENGINEHOOK_* Display/Controls env options
    if "enginehook" in by_id:
        eh = by_id["enginehook"]
        p0 = eh["pages"][0]["id"]
        s0 = eh["pages"][0]["sections"][0]["id"]
        append_if_missing(eh, p0, s0, make_toggle("enginehook_fullscreen", "false", "env", "ENGINEHOOK_FULLSCREEN", pool, first_launch=True))
        for opt in [
            make_toggle("enginehook_mnk", "true", "env", "ENGINEHOOK_MNK", pool, true_val="1", false_val="0"),
            make_select("prompts", ["default", "xbox-keys", "playstation", "auto"], "default", "env", "ENGINEHOOK_PROMPTS", pool, at_launch=True),
            make_select("ds_triggers", ["default", "1", "0"], "default", "env", "ENGINEHOOK_DUALSENSE", pool, at_launch=True),
            make_toggle("enginehook_generic_pads", "true", "env", "ENGINEHOOK_GENERIC_PADS", pool),
            make_toggle("pad_rumble", "true", "env", "ENGINEHOOK_PAD_VIBRATION", pool),
            make_select("enginehook_rumble_gain", ["default", "0", "0.5", "1.5", "2"], "default", "env", "ENGINEHOOK_PAD_RUMBLE_GAIN", pool, at_launch=True),
            make_select("ds_trigger_strength", ["default", "medium", "weak", "off"], "default", "env", "ENGINEHOOK_PAD_TRIGGER_STRENGTH", pool, at_launch=True),
            make_toggle("enginehook_speed_limiter", "true", "env", "ENGINEHOOK_PAD_SPEED_LIMITER", pool),
            make_select("sensitivity", ["default", "0.0005", "0.001", "0.0025", "0.004"], "default", "env", "ENGINEHOOK_MOUSE_SENS", pool, at_launch=True),
            make_toggle("invert_y", "false", "env", "ENGINEHOOK_MOUSE_INVERT_Y", pool),
            make_select("vehicle_auto_center", ["default", "1", "0"], "default", "env", "ENGINEHOOK_VEHICLE_AUTO_CENTER", pool, at_launch=True),
        ]:
            append_if_missing(eh, "controls", "c-input", opt)


def fix_vodka_continued_targets(vc_profile: dict, vodka08: dict):
    """Verify every vodka-continued addOptions target exists in vodka-08/vodka-09."""
    pages = {pg["id"]: set(s["id"] for s in pg.get("sections", [])) for pg in vodka08.get("pages", [])}
    for ao in vc_profile["addOptions"]:
        pg, sc = ao["pageId"], ao["sectionId"]
        if pg not in pages or sc not in pages[pg]:
            raise ValueError(f"vodka-continued addOption {ao['option']['key']} targets unknown {pg}/{sc}")


def check_env_writers(profile: dict, by_id: dict[str, dict], errors: list[str]):
    """Reject competing unconditional assignments, including inherited options."""
    chain = []
    current = profile
    while current is not None:
        if current in chain:
            errors.append(f"{profile['id']}: circular profile inheritance")
            return
        chain.append(current)
        parent = current.get("extends")
        if not parent:
            break
        current = by_id.get(parent)
        if current is None:
            errors.append(f"{profile['id']}: unknown base profile {parent}")
            return

    options: dict[str, dict] = {}
    for layer in reversed(chain):
        for key in layer.get("removeOptions", []):
            options.pop(key, None)
        for key, patch in layer.get("overrideOptions", {}).items():
            if key in options:
                options[key] = {**options[key], **patch}
        for page in layer.get("pages", []):
            for section in page.get("sections", []):
                for option in section.get("options", []):
                    options[option["key"]] = option
        for entry in layer.get("addOptions", []):
            option = entry.get("option", entry)
            options[option["key"]] = option

    seen: dict[str, str] = {}
    for key, option in options.items():
        if (option.get("target") != "env" or option.get("envJoinToken")
                or option.get("dependsOn") or option.get("specialRule")):
            continue
        name = (option.get("targetKey") or key).casefold()
        # ReVIctory deliberately applies its optional advanced overrides last.
        if (profile["id"] == "revictory" and key == "ov_" + name
                and option.get("advanced") and option.get("emitWhen") == "nonEmpty"):
            continue
        if name in seen:
            errors.append(f"{profile['id']}: {seen[name]} and {key} both write {name}")
        seen[name] = key


def validate_catalog(profiles: list[dict]):
    errors: list[str] = []
    if not profiles:
        errors.append("The catalog must contain at least one profile")
    seen_ids: set[str] = set()
    by_id: dict[str, dict] = {}
    for p in profiles:
        pid = p["id"]
        if not pid.strip() or pid.casefold() in seen_ids:
            errors.append(f"Duplicate profile id: {pid}")
        seen_ids.add(pid.casefold())
        by_id[pid] = p

        # Check title / description / badge 4 languages (skip pure extends that omit optional fields)
        for field in ("title", "description", "badge"):
            if field in p and isinstance(p[field], dict):
                for l in LANGS:
                    if not p[field].get(l, "").strip():
                        errors.append(f"{pid}.{field}.{l} is empty")

        opt_keys: set[str] = set()
        for pg in p.get("pages", []):
            for l in LANGS:
                if not pg.get("title", {}).get(l, "").strip():
                    errors.append(f"{pid}/{pg['id']}.title.{l} is empty")
            for sec in pg.get("sections", []):
                for l in LANGS:
                    if not sec.get("title", {}).get(l, "").strip():
                        errors.append(f"{pid}/{pg['id']}/{sec['id']}.title.{l} is empty")
                for o in sec.get("options", []):
                    k = o["key"]
                    if k in opt_keys:
                        errors.append(f"{pid}: duplicate option key {k}")
                    opt_keys.add(k)
                    lbl = o.get("label", {})
                    desc = o.get("description", {})
                    for l in LANGS:
                        if not lbl.get(l, "").strip():
                            errors.append(f"{pid}/{k}.label.{l} is empty")
                        if desc.get(l) and desc.get(l).strip() == lbl.get(l, "").strip():
                            errors.append(f"{pid}/{k}: label == description ({l})")
                    for ch in o.get("choices", []):
                        for l in LANGS:
                            if not ch.get("label", {}).get(l, "").strip():
                                errors.append(f"{pid}/{k}/{ch['value']}.label.{l} is empty")

        for ao in p.get("addOptions", []):
            o = ao.get("option", {})
            k = o.get("key", "?")
            lbl = o.get("label", {})
            for l in LANGS:
                if not lbl.get(l, "").strip():
                    errors.append(f"{pid}/addOptions/{k}.label.{l} is empty")
            for ch in o.get("choices", []):
                for l in LANGS:
                    if not ch.get("label", {}).get(l, "").strip():
                        errors.append(f"{pid}/addOptions/{k}/{ch['value']}.label.{l} is empty")

    for profile in profiles:
        check_env_writers(profile, by_id, errors)

    if errors:
        print(f"VALIDATION FAILED ({len(errors)} errors):", file=sys.stderr)
        for e in errors[:40]:
            print("  -", e, file=sys.stderr)
        sys.exit(1)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--profiles", required=True, type=Path, help="Path to launch-profiles.json")
    ap.add_argument("--schemas-dir", type=Path, help="Directory with *__settings_schema.json")
    ap.add_argument("--clancy-catalog", type=Path, help="Path to clancy settings-catalog TSV")
    ap.add_argument("--upstream-sources", type=Path, help="Directory with upstream_sources/")
    ap.add_argument("--binary-audit", type=Path, help="Path to binary_audit.json")
    mode = ap.add_mutually_exclusive_group()
    mode.add_argument("--validate-only", action="store_true", help="Check the existing catalog without external inputs")
    mode.add_argument("--write", action="store_true", help="Write updated launch-profiles.json in place")
    args = ap.parse_args()

    if not args.validate_only:
        required = ("schemas_dir", "clancy_catalog", "upstream_sources", "binary_audit")
        missing = ["--" + name.replace("_", "-") for name in required if getattr(args, name) is None]
        if missing:
            ap.error("generation requires " + ", ".join(missing))
    doc = json.loads(args.profiles.read_text(encoding="utf-8-sig"))
    if not isinstance(doc, dict) or not isinstance(doc.get("profiles"), list):
        ap.error("expected a JSON object containing a profiles array")
    if args.validate_only:
        validate_catalog(doc["profiles"])
        print(f"Validated {len(doc['profiles'])} profiles in {len(LANGS)} languages")
        return

    # Keep original 12 profiles as base (strip any previously generated new profiles for idempotency)
    new_ids = {
        "vodka-continued", "beer", "larp-more-better", "larp-sandwich",
        "gimzzy-larp", "nerr-6", "clancy", "tequila", "darner", "vividia", "yukibare", "coroq",
    }
    base_profiles = [p for p in doc["profiles"] if p["id"] not in new_ids]
    refresh_generated_help(base_profiles)
    pool = build_template_pool(base_profiles)

    ba_list = json.loads(args.binary_audit.read_text(encoding="utf-8"))
    bin_envs = {x["repo"]: set(x.get("binaryEnvVars", [])) for x in ba_list}

    # Build reference option map from vodka-08 + suspect + larp-upstream for settings.rs ports
    ref_map: dict[str, dict] = {}
    for pid in ("suspect", "vodka-08", "larp-upstream"):
        p = next((x for x in base_profiles if x["id"] == pid), None)
        if not p:
            continue
        for pg in p.get("pages", []):
            for s in pg.get("sections", []):
                for o in s.get("options", []):
                    if o.get("target") == "ini" and o["key"] not in ref_map and shared_template(pid, o):
                        ref_map[o["key"]] = o

    # Upgrade 5 drifted existing profiles
    upgrade_existing_profiles(base_profiles, args.schemas_dir, pool)

    # Generate 12 brand-new verified profiles
    generated: list[dict] = []

    # 1. vodka-continued (extends vodka-09)
    vodka08 = next(p for p in base_profiles if p["id"] == "vodka-08")
    vc = build_vodka_continued_profile(pool)
    fix_vodka_continued_targets(vc, vodka08)
    generated.append(vc)

    # 2–6. Five canonical settings-schema v1.0 ports
    schema_specs = [
        (
            "beer", ["Beer-XOF/Beer"],
            L("Beer 专项配置", "Beer 專項設定", "Beer Settings", "Beer 専用設定"),
            L("直接同步自 beer.exe settings-schema，覆盖显示、路径追踪、RenoDX HDR、超分与帧生成、DualSense、天气修复及全量实验画质。",
              "直接同步自 beer.exe settings-schema，涵蓋顯示、路徑追蹤、RenoDX HDR、超分與幀生成、DualSense、天氣修復及全量實驗畫質。",
              "Synced from beer.exe settings-schema covering Display, Path Tracing, RenoDX HDR, Upscaling/FG, DualSense, Weather, and full graphics tuning.",
              "beer.exe settings-schema に準拠し、表示・パストレーシング・RenoDX HDR・超解像・DualSense・天候・詳細画質を網羅します。"),
            L("Beer", "Beer", "Beer", "Beer"),
            "direct", args.schemas_dir / "Beer-XOF_Beer__settings_schema.json", "BEER_SKIP_INTRO",
        ),
        (
            "larp-more-better", ["larp-more-better/larp-more-better"],
            L("Larp More Better 专项配置", "Larp More Better 專項設定", "Larp More Better Settings", "Larp More Better 専用設定"),
            L("直接同步自 LMB settings-schema，覆盖显示、RenoDX HDR、DLSS/FSR/XeSS、光线重建、帧生成与全部引擎画质参数。",
              "直接同步自 LMB settings-schema，涵蓋顯示、RenoDX HDR、DLSS/FSR/XeSS、光線重建、幀生成與全部引擎畫質參數。",
              "Synced from LMB settings-schema covering Display, RenoDX HDR, DLSS/FSR/XeSS, Ray Reconstruction, Frame Generation, and all engine picture knobs.",
              "LMB settings-schema に準拠し、表示・RenoDX HDR・超解像・レイ再構築・フレーム生成・詳細画質を網羅します。"),
            L("LMB", "LMB", "LMB", "LMB"),
            "direct", args.schemas_dir / "larp-more-better_larp-more-better__settings_schema.json", "LARP_SKIP_INTRO",
        ),
        (
            "larp-sandwich", ["MishuMocha/LarpSandwich"],
            L("LarpSandwich 专项配置", "LarpSandwich 專項設定", "LarpSandwich Settings", "LarpSandwich 専用設定"),
            L("直接同步自 LarpSandwich settings-schema，覆盖显示、DLSS 5 神经渲染、RenoDX HDR、超分与帧生成及全量画质微调。",
              "直接同步自 LarpSandwich settings-schema，涵蓋顯示、DLSS 5 神經渲染、RenoDX HDR、超分與幀生成及全量畫質微調。",
              "Synced from LarpSandwich settings-schema covering Display, DLSS 5 Neural Rendering, RenoDX HDR, Upscaling/FG, and full picture tuning.",
              "LarpSandwich settings-schema に準拠し、表示・DLSS 5 ニューラル描画・RenoDX HDR・超解像・詳細画質を網羅します。"),
            L("LarpSandwich", "LarpSandwich", "LarpSandwich", "LarpSandwich"),
            "direct", args.schemas_dir / "MishuMocha_LarpSandwich__settings_schema.json", "LARP_SKIP_INTRO",
        ),
        (
            "gimzzy-larp", ["gimzzy/GimzzyLarp"],
            L("GimzzyLarp 专项配置", "GimzzyLarp 專項設定", "GimzzyLarp Settings", "GimzzyLarp 専用設定"),
            L("直接同步自 GimzzyLarp settings-schema，覆盖画质预设、省显存模式、反射噪点过滤、DualSense 触觉/扬声器/灯条、TrueKeys 与全部实验项。",
              "直接同步自 GimzzyLarp settings-schema，涵蓋畫質預設、省顯存模式、反射噪點過濾、DualSense 觸覺/揚聲器/燈條、TrueKeys 與全部實驗項。",
              "Synced from GimzzyLarp settings-schema covering presets, Memory Saver, speckle filter, DualSense haptics/speaker/lightbar, TrueKeys, and full tuning.",
              "GimzzyLarp settings-schema に準拠し、プリセット・省 VRAM・反射ノイズフィルタ・DualSense・TrueKeys・詳細画質を網羅します。"),
            L("GimzzyLarp", "GimzzyLarp", "GimzzyLarp", "GimzzyLarp"),
            "direct", args.schemas_dir / "gimzzy_GimzzyLarp__settings_schema.json", "LARP_SKIP_INTRO",
        ),
        (
            "nerr-6", ["kodachromez/nerr-kodachrome"],
            L("Nerr 6.x 专项配置", "Nerr 6.x 專項設定", "Nerr 6.x Settings", "Nerr 6.x 専用設定"),
            L("直接同步自 Nerr 6.0.1 settings-schema，覆盖显示、RenoDX HDR、DLSS/FSR/XeSS/DittoSR 超分、Skodar/MVFG 帧生成与全量画质微调（Nerr 7.x 原生版自动让位）。",
              "直接同步自 Nerr 6.0.1 settings-schema，涵蓋顯示、RenoDX HDR、DLSS/FSR/XeSS/DittoSR 超分、Skodar/MVFG 幀生成與全量畫質微調（Nerr 7.x 原生版自動讓位）。",
              "Synced from Nerr 6.0.1 settings-schema covering Display, RenoDX HDR, DLSS/FSR/XeSS/DittoSR, Skodar/MVFG Frame Gen, and full picture tuning (Nerr 7.x native yields automatically).",
              "Nerr 6.0.1 settings-schema に準拠し、表示・RenoDX HDR・各種超解像・Skodar/MVFG・詳細画質を網羅します（Nerr 7.x ネイティブ版は自動除外）。"),
            L("Nerr 6", "Nerr 6", "Nerr 6", "Nerr 6"),
            "direct", args.schemas_dir / "kodachromez_nerr-kodachrome__settings_schema.json", "LARP_SKIP_INTRO",
        ),
    ]
    for pid, repos, title, desc, badge, layout, spath, skip_env in schema_specs:
        env_set = bin_envs.get(repos[0], set())
        generated.append(build_schema_profile(
            pid, repos, title, desc, badge, layout, spath, pool,
            skip_intro_env=skip_env if skip_env in env_set else None,
        ))

    # 7. Clancy (from settings-catalog TSV)
    generated.append(build_clancy_profile(args.clancy_catalog, bin_envs.get("ka1qux/clancy-larp", set()), pool))

    # 8. Tequila (from settings.rs + verified LARP_* env)
    tq_rs = parse_settings_rs_keys(args.upstream_sources / "recompdev_tequila" / "crates__larp-game__src__settings.rs")
    tq_envs = bin_envs.get("recompdev/tequila", set())
    tq_extra = []
    for k, env, vals, dval in [
        ("prompts", "LARP_PROMPTS", ["default", "auto", "xbox", "playstation", "keyboard"], "default"),
    ]:
        if env in tq_envs:
            tq_extra.append(make_select(k, vals, dval, "env", env, pool, at_launch=True))
    generated.append(build_ini_port_from_reference(
        "tequila", ["recompdev/tequila"],
        L("Tequila 专项配置", "Tequila 專項設定", "Tequila Settings", "Tequila 専用設定"),
        L("面向 NVIDIA RTX 的 Tequila 完整配置档，覆盖显示、HDR、Beer 光线重建、DLSS 5 神经渲染、Frame Warp 与全量 settings.ini 画质项。",
          "面向 NVIDIA RTX 的 Tequila 完整設定檔，涵蓋顯示、HDR、Beer 光線重建、DLSS 5 神經渲染、Frame Warp 與全量 settings.ini 畫質項。",
          "Full Tequila profile for NVIDIA RTX covering Display, HDR, Beer Ray Reconstruction, DLSS 5 Neural Rendering, Frame Warp, and full settings.ini tuning.",
          "NVIDIA RTX 向け Tequila の完全設定プロファイル。表示・HDR・Beer RR・DLSS 5・Frame Warp と settings.ini を網羅します。"),
        L("Tequila", "Tequila", "Tequila", "Tequila"),
        "direct", "LARP", tq_envs, tq_rs, ref_map, pool,
        make_standard_cli_options(pool, include_lang=False, include_budgets=True, include_unimpl=True,
                                  include_skip_intro_env="LARP_SKIP_INTRO" if "LARP_SKIP_INTRO" in tq_envs else None),
        tq_extra,
    ))

    # 9. Darner (from darner-game/settings.rs + verified DARNER_* env + --console/--lang)
    dn_rs = parse_settings_rs_keys(args.upstream_sources / "TrustNo1_Darner" / "crates__darner-game__src__settings.rs")
    dn_envs = bin_envs.get("TrustNo1/Darner", set())
    dn_extra = []
    for k, env, vals in [
        ("display_mode", "DARNER_DISPLAY_MODE", ["default", "windowed", "borderless"]),
        ("hdr", "DARNER_HDR", ["default", "0", "1"]),
        ("controls", "DARNER_CONTROLS", ["default", "auto", "mnk", "pad"]),
    ]:
        if env in dn_envs:
            dn_extra.append(make_select(k, vals, "default", "env", env, pool, at_launch=True))
    generated.append(build_ini_port_from_reference(
        "darner", ["TrustNo1/Darner"],
        L("Darner 专项配置", "Darner 專項設定", "Darner Settings", "Darner 専用設定"),
        L("升级自原 15 项环境变量版，完整接入 Darner settings.ini 画质、超分、帧生成、Frame Warp、曝光与实验画质参数。",
          "升級自原 15 項環境變數版，完整接入 Darner settings.ini 畫質、超分、幀生成、Frame Warp、曝光與實驗畫質參數。",
          "Upgraded from the 15-option env profile to full Darner settings.ini picture, upscaling, frame generation, Frame Warp, exposure, and advanced tuning.",
          "従来の 15 項目から Darner settings.ini の全画質・超解像・フレーム生成・Frame Warp・詳細設定へ拡張しました。"),
        L("Darner", "Darner", "Darner", "Darner"),
        "data-subdir", "DARNER", dn_envs, dn_rs, ref_map, pool,
        make_standard_cli_options(pool, include_lang=True, include_budgets=False, include_unimpl=False),
        dn_extra,
    ))

    # 10. VIvidia (from victory-game/settings.rs + verified VICTORY_* env)
    vv_rs = parse_settings_rs_keys(args.upstream_sources / "RedLightDOWN_VIvidia" / "crates__victory-game__src__settings.rs")
    vv_envs = bin_envs.get("RedLightDOWN/VIvidia", set())
    vv_extra = []
    for k, env, vals in [
        ("display_mode", "VICTORY_DISPLAY_MODE", ["default", "windowed", "borderless"]),
        ("controls", "VICTORY_CONTROLS", ["default", "auto", "mnk", "pad"]),
        ("prompts", "VICTORY_PROMPTS", ["default", "auto", "xbox", "playstation", "keyboard"]),
    ]:
        if env in vv_envs:
            vv_extra.append(make_select(k, vals, "default", "env", env, pool, at_launch=True))
    generated.append(build_ini_port_from_reference(
        "vividia", ["RedLightDOWN/VIvidia"],
        L("VIvidia 专项配置", "VIvidia 專項設定", "VIvidia Settings", "VIvidia 専用設定"),
        L("适配 VIvidia 5.0 的完整 settings.ini 与 VICTORY_* 配置档，覆盖显示、DLSS/FSR/DittoSR、Streamline 帧生成、曝光与全量画质项。",
          "適配 VIvidia 5.0 的完整 settings.ini 與 VICTORY_* 設定檔，涵蓋顯示、DLSS/FSR/DittoSR、Streamline 幀生成、曝光與全量畫質項。",
          "Full VIvidia 5.0 settings.ini and VICTORY_* profile covering Display, DLSS/FSR/DittoSR, Streamline Frame Gen, exposure, and graphics tuning.",
          "VIvidia 5.0 向けの settings.ini および VICTORY_* 完全プロファイル。表示・超解像・Streamline フレーム生成・詳細画質を網羅します。"),
        L("VIvidia", "VIvidia", "VIvidia", "VIvidia"),
        "data-subdir", "VICTORY", vv_envs, vv_rs, ref_map, pool,
        make_standard_cli_options(pool, include_lang=True, include_budgets=True, include_unimpl=True),
        vv_extra,
    ))

    # 11. Yukibare (from darner-game/settings.rs + verified YUKIBARE_* env + play --series-s)
    yk_rs = parse_settings_rs_keys(args.upstream_sources / "naixue2233_yukibare" / "crates__darner-game__src__settings.rs")
    yk_envs = bin_envs.get("naixue2233/yukibare", set())
    yk_cli = [
        make_toggle("series_s_flag", "false", "cli", "", pool, cli_args=["--series-s"], first_launch=True),
    ]
    yk_extra = []
    for k, env, vals in [
        ("controls", "YUKIBARE_CONTROLS", ["default", "auto", "mnk", "pad"]),
        ("prompts", "YUKIBARE_PROMPTS", ["default", "auto", "xbox", "playstation", "keyboard"]),
    ]:
        if env in yk_envs:
            yk_extra.append(make_select(k, vals, "default", "env", env, pool, at_launch=True))
    for k, env in [
        ("yukibare_ambient", "YUKIBARE_AMBIENT"),
        ("yukibare_ambient_air", "YUKIBARE_AMBIENT_AIR"),
        ("yukibare_ambient_area", "YUKIBARE_AMBIENT_AREA"),
    ]:
        yk_extra.append(make_toggle(k, "true", "env", env, pool))
    generated.append(build_ini_port_from_reference(
        "yukibare", ["naixue2233/yukibare"],
        L("Yukibare 专项配置", "Yukibare 專項設定", "Yukibare Settings", "Yukibare 専用設定"),
        L("覆盖 Yukibare settings.ini 全量画面参数、Series S 低显存开关、环境光增强与键鼠手柄提示设置。",
          "涵蓋 Yukibare settings.ini 全量畫面參數、Series S 低顯存開關、環境光增強與鍵鼠手把提示設定。",
          "Covers Yukibare settings.ini picture tuning, Series S mode, custom ambient lighting switches, and input prompts.",
          "Yukibare の settings.ini 画質設定、Series S モード、環境光拡張、入力設定を網羅します。"),
        L("Yukibare", "Yukibare", "Yukibare", "Yukibare"),
        "data-subdir", "YUKIBARE", yk_envs, yk_rs, ref_map, pool,
        yk_cli, yk_extra,
    ))

    # 12. Coroq (binary-verified COROQ_* env + CLI)
    generated.append(build_coroq_profile(bin_envs.get("EternalEXE/coroq", set()), pool))

    all_profiles = base_profiles + generated
    validate_catalog(all_profiles)

    doc["profiles"] = all_profiles
    out_text = json.dumps(doc, ensure_ascii=False, indent=2) + "\n"
    if args.write:
        args.profiles.write_text(out_text, encoding="utf-8")

    print(f"SUCCESS: {len(all_profiles)} profiles ({len(out_text.encode('utf-8')):,} bytes uncompressed)")
    for p in all_profiles:
        cnt = sum(len(s["options"]) for pg in p.get("pages", []) for s in pg.get("sections", []))
        add_cnt = len(p.get("addOptions", []))
        ext = f" (extends {p['extends']} +{add_cnt})" if "extends" in p else ""
        print(f"  {p['id']:18s} | repos={str(p.get('matchRepos', [])):52s} | opts={cnt:3d}{ext}")


if __name__ == "__main__":
    main()
