// SettingsStore — thin SharedPreferences wrapper for the launcher's
// user-tweakable behaviour flags. Kept deliberately tiny: one prefs
// file, raw key/value access, no observer plumbing — Settings UI
// reads/writes directly and the consumers (LauncherActivity) re-read
// on every relevant lifecycle event.
//
// Default for both flags is OFF so the launcher behaves identically
// to its current manual-only operation until the user opts in. We
// store them under a dedicated `launcher_settings` prefs file rather
// than mixing into TokenStore's `launcher_tokens` to keep secrets
// and behaviour flags on separate disk-level lifecycles (clearing
// the token shouldn't wipe sync preferences, and vice-versa).

package dev.silksong.launcher

import android.content.Context
import android.content.SharedPreferences
import java.io.File

class SettingsStore(context: Context) {

    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    /**
     * Start the game as soon as the app is opened, as if Launch had been
     * tapped -- so auto-pull, the mods check and the build checks all still
     * run first. Launcher-only, so not exported to the game. Default OFF.
     */
    var autoLaunch: Boolean
        get() = prefs.getBoolean(KEY_AUTO_LAUNCH, false)
        set(value) { prefs.edit().putBoolean(KEY_AUTO_LAUNCH, value).apply() }

    var autoPull: Boolean
        get() = prefs.getBoolean(KEY_AUTO_PULL, false)
        set(value) { prefs.edit().putBoolean(KEY_AUTO_PULL, value).apply() }

    var autoPush: Boolean
        get() = prefs.getBoolean(KEY_AUTO_PUSH, false)
        set(value) { prefs.edit().putBoolean(KEY_AUTO_PUSH, value).apply() }

    /** Mirror saves to /storage/emulated/0/Documents/SilksongSaves for rootless Syncthing/external sync. */
    var localSaveSync: Boolean
        get() = prefs.getBoolean(KEY_LOCAL_SAVE_SYNC, true)
        set(value) { prefs.edit().putBoolean(KEY_LOCAL_SAVE_SYNC, value).apply() }

    enum class PerfOverlayMode { OFF, MINIMAL, DETAILED }

    enum class PortingProfile(val key: String) {
        FASTEST("fastest"),
        BALANCED("balanced"),
        MAX_OPT("max_opt"),
        ;
        companion object {
            fun fromKey(k: String?): PortingProfile = values().firstOrNull { it.key == k } ?: FASTEST
        }
    }

    enum class TargetFpsOption(val fps: Int) {
        AUTO(0), FPS_120(120), FPS_90(90), FPS_60(60), FPS_30(30);
        companion object {
            fun fromFps(v: Int): TargetFpsOption = values().firstOrNull { it.fps == v } ?: AUTO
        }
    }

    enum class ResolutionOption(val shortSide: Int) {
        NATIVE(0), P1080(1080), P900(900), P720(720), P540(540);
        companion object {
            fun fromShortSide(v: Int): ResolutionOption = values().firstOrNull { it.shortSide == v } ?: NATIVE
        }
    }

    enum class WorldScaleMode(val key: String) {
        DYNAMIC("dynamic"),
        P60("60"),
        P65("65"),
        P75("75"),
        P85("85"),
        P100("100"),
        ;
        companion object {
            fun fromKey(k: String?): WorldScaleMode = values().firstOrNull { it.key == k } ?: DYNAMIC
        }
    }

    enum class ShaderQualityMode(val key: String) {
        MOBILE("mobile"),
        HIGH("high"),
        ;
        companion object {
            fun fromKey(k: String?): ShaderQualityMode = values().firstOrNull { it.key == k } ?: MOBILE
        }
    }

    enum class BlurQuality(val key: String) {
        FAST_BG("fast_bg"), REDUCED("reduced"), FULL("full"), OFF("off");
        companion object {
            fun fromKey(k: String?): BlurQuality = values().firstOrNull { it.key == k } ?: FAST_BG
        }
    }

    enum class GraphicsTier(val key: String) {
        AUTO("auto"),
        VERY_LOW("very_low"),
        LOW("low"),
        MEDIUM("medium"),
        HIGH("high"),
        ;
        companion object {
            fun fromKey(k: String?): GraphicsTier = values().firstOrNull { it.key == k } ?: AUTO
        }
    }

    enum class TextureCompression(val key: String) {
        BALANCED("balanced"),
        PERFORMANCE("performance"),
        QUALITY("quality"),
        OFF("off"),
        ;
        companion object {
            fun fromKey(k: String?): TextureCompression = values().firstOrNull { it.key == k } ?: BALANCED
        }
    }

    /**
     * Master graphics preset that configures all underlying GPU/effect knobs in one pick.
     * Order matches R.array.settings_graphics_presets.
     */
    enum class GraphicsPreset(val key: String) {
        BALANCED("balanced"),
        PERFORMANCE("performance"),
        QUALITY("quality"),
        ORIGINAL("original"),
        CUSTOM("custom"),
        ;
        companion object {
            fun fromKey(k: String?): GraphicsPreset = values().firstOrNull { it.key == k } ?: BALANCED
        }
    }

    enum class BloomQuality(val key: String) {
        FULL("full"), FAST("fast"), OFF("off");
        companion object {
            fun fromKey(k: String?): BloomQuality = values().firstOrNull { it.key == k } ?: FAST
        }
    }

    enum class FilmGrainMode(val key: String) {
        DEFAULT("default"), CLEAN("clean"), ULTRA_CLEAN("ultra_clean");
        companion object {
            fun fromKey(k: String?): FilmGrainMode = values().firstOrNull { it.key == k } ?: CLEAN
        }
    }

    enum class ParticleDensity(val pct: Int) {
        P100(100), P75(75), P50(50), P25(25);
        companion object {
            fun fromPct(v: Int): ParticleDensity = values().firstOrNull { it.pct == v } ?: P100
        }
    }

    enum class VisualMode(val key: String) {
        CLASSIC("classic"),
        VIBRANT("vibrant"),
        BOSS_CLARITY("boss_clarity"),
        NOIR("noir"),
        GOLDEN("golden"),
        ;
        companion object {
            fun fromKey(k: String?): VisualMode = values().firstOrNull { it.key == k } ?: CLASSIC
        }
    }

    /**
     * The in-game OnGUI overlay (PerfOverlay.cs, Unity side): off, minimal
     * (just the FPS number) or detailed (FPS, frame breakdown, CPU, GPU, RAM
     * and battery). Handed to the game by [exportForGame].
     *
     * Persisted as the original `perf_overlay` on/off key plus a separate
     * `perf_overlay_mode`, so a setting saved before the mode existed reads
     * back as DETAILED -- the only look the overlay had then.
     */
    var perfOverlayMode: PerfOverlayMode
        get() = when {
            !prefs.getBoolean(KEY_PERF_OVERLAY, false) -> PerfOverlayMode.OFF
            prefs.getString(KEY_PERF_OVERLAY_MODE, MODE_DETAILED) == MODE_MINIMAL -> PerfOverlayMode.MINIMAL
            else -> PerfOverlayMode.DETAILED
        }
        set(value) {
            val edit = prefs.edit().putBoolean(KEY_PERF_OVERLAY, value != PerfOverlayMode.OFF)
            if (value != PerfOverlayMode.OFF)
                edit.putString(KEY_PERF_OVERLAY_MODE,
                               if (value == PerfOverlayMode.MINIMAL) MODE_MINIMAL else MODE_DETAILED)
            edit.apply()
        }

    /**
     * When enabled, skip Silksong's startup intro (studio logos +
     * opening quote) and go straight to loading the main menu. Read
     * via JNI from the game process at boot from this SAME prefs file;
     * the actual skip lives in IntroSkipper.cs (Unity side) which
     * short-circuits StartManager's intro animator to the loading
     * state. The unavoidable loading/save-icon screen still shows
     * briefly while the menu finishes loading. Default OFF (vanilla
     * intro). Takes effect on next game launch.
     */
    var skipIntro: Boolean
        get() = prefs.getBoolean(KEY_SKIP_INTRO, false)
        set(value) { prefs.edit().putBoolean(KEY_SKIP_INTRO, value).apply() }

    /**
     * Dual-screen support. When enabled, the Unity side (DualScreenV2, one of
     * the patches compiled on the device) activates a secondary display and
     * draws its own inventory / crest / tasks / journal / map screens on it,
     * built from the game's own data and driven by touch. Read via JNI from the
     * game process at boot from this SAME prefs file. Defaults ON, so the
     * switch is for turning it OFF; it is inert on a device with no second
     * display.
     */
    var dualScreen: Boolean
        get() = prefs.getBoolean(KEY_DUAL_SCREEN, true)
        set(value) { prefs.edit().putBoolean(KEY_DUAL_SCREEN, value).apply() }

    /**
     * Also keep the original health / crest / silk / equipped-tool HUD on the main screen
     * while dual-screen rendering is active. Defaults OFF and is exported
     * for the next game launch. Has no effect without a working second screen.
     */
    var showTopHud: Boolean
        get() = prefs.getBoolean(KEY_SHOW_TOP_HUD, false)
        set(value) { prefs.edit().putBoolean(KEY_SHOW_TOP_HUD, value).apply() }

    /**
     * Unlock the aspect ratio.
     *
     * Silksong clamps the shape it renders into to between 1.6 : 1 and
     * 2.3916667 : 1 and letterboxes the rest, which never shows on a 16:9
     * monitor and always shows on the screens Android actually has -- a
     * foldable's inner screen is about 1.16 : 1, its cover screen about
     * 2.46 : 1, and a 4:3 handheld 1.33 : 1. When this is on, the build's
     * woven gate widens that range so the game renders at the screen's own
     * proportions and the bars go away.
     *
     * Default OFF, and deliberately so: the same clamp drives the camera, so
     * opening it also pulls the camera back and shows more of the world than
     * the art was framed for. On a foldable that is a full screen; it can also
     * look wrong. Only the player can make that trade.
     *
     * Costs a relaunch, not a rebuild -- the weave is always in the build and
     * this only decides whether the gate is opened. Inert on an ordinary
     * phone, whose aspect is already inside the game's own range.
     */
    var wideAspect: Boolean
        get() = prefs.getBoolean(KEY_WIDE_ASPECT, false)
        set(value) { prefs.edit().putBoolean(KEY_WIDE_ASPECT, value).apply() }

    /**
     * Direct present: the game shell stamps each frame with a presentation
     * time, so Android shows the newest frame at every refresh instead of
     * queueing them one per refresh (shell/DirectPresent.java). Cuts a press
     * at 60 Hz from 60-80 ms to about 45 ms on screen.
     *
     * Defaults ON. The switch is for turning it off if a device shows
     * glitches: without a queue, a frame that misses a refresh is shown a
     * refresh late rather than hidden behind a queued one. Read by the game at
     * launch, so it takes effect on the next one.
     */
    var directPresent: Boolean
        get() = prefs.getBoolean(KEY_DIRECT_PRESENT, false)
        set(value) { prefs.edit().putBoolean(KEY_DIRECT_PRESENT, value).apply() }

    /** Porting speed profile (Fastest uses dead-DLL pruning + Full Generic Sharing + tiered -O0/-Os). */
    var portingProfile: PortingProfile
        get() = PortingProfile.fromKey(prefs.getString(KEY_PORTING_PROFILE, PortingProfile.FASTEST.key))
        set(value) { prefs.edit().putString(KEY_PORTING_PROFILE, value.key).apply() }

    /** ADPF PerformanceHintManager + 2D GPU / Boehm GC tuning for locked 90 FPS at full native res. */
    var perfBoost: Boolean
        get() = prefs.getBoolean(KEY_PERF_BOOST, true)
        set(value) { prefs.edit().putBoolean(KEY_PERF_BOOST, value).apply() }

    var targetFps: TargetFpsOption
        get() = TargetFpsOption.fromFps(prefs.getInt(KEY_TARGET_FPS, 0))
        set(value) { prefs.edit().putInt(KEY_TARGET_FPS, value.fps).apply() }

    var renderResolution: ResolutionOption
        get() = ResolutionOption.fromShortSide(prefs.getInt(KEY_RENDER_SHORT_SIDE, 0))
        set(value) { prefs.edit().putInt(KEY_RENDER_SHORT_SIDE, value.shortSide).apply() }

    var worldScale: WorldScaleMode
        get() = WorldScaleMode.fromKey(prefs.getString(KEY_WORLD_SCALE, WorldScaleMode.DYNAMIC.key))
        set(value) { prefs.edit().putString(KEY_WORLD_SCALE, value.key).apply() }

    var shaderQuality: ShaderQualityMode
        get() = ShaderQualityMode.fromKey(prefs.getString(KEY_SHADER_QUALITY, ShaderQualityMode.MOBILE.key))
        set(value) { prefs.edit().putString(KEY_SHADER_QUALITY, value.key).apply() }

    var blurQuality: BlurQuality
        get() = BlurQuality.fromKey(prefs.getString(KEY_BLUR_QUALITY, BlurQuality.FAST_BG.key))
        set(value) { prefs.edit().putString(KEY_BLUR_QUALITY, value.key).apply() }

    var graphicsTier: GraphicsTier
        get() = GraphicsTier.fromKey(prefs.getString(KEY_GRAPHICS_TIER, GraphicsTier.AUTO.key))
        set(value) { prefs.edit().putString(KEY_GRAPHICS_TIER, value.key).apply() }

    var textureCompression: TextureCompression
        get() = TextureCompression.fromKey(prefs.getString(KEY_TEXTURE_COMPRESSION, TextureCompression.BALANCED.key))
        set(value) { prefs.edit().putString(KEY_TEXTURE_COMPRESSION, value.key).apply() }

    var graphicsPreset: GraphicsPreset
        get() = GraphicsPreset.fromKey(prefs.getString(KEY_GRAPHICS_PRESET, GraphicsPreset.BALANCED.key))
        set(value) { prefs.edit().putString(KEY_GRAPHICS_PRESET, value.key).apply() }

    /** Applies a coordinated preset to every underlying graphics/performance knob. */
    fun applyGraphicsPreset(preset: GraphicsPreset) {
        graphicsPreset = preset
        when (preset) {
            GraphicsPreset.PERFORMANCE -> {
                perfBoost = true
                worldScale = WorldScaleMode.DYNAMIC
                graphicsTier = GraphicsTier.VERY_LOW
                shaderQuality = ShaderQualityMode.MOBILE
                renderResolution = ResolutionOption.NATIVE
                blurQuality = BlurQuality.FAST_BG
                bloomQuality = BloomQuality.OFF
                filmGrain = FilmGrainMode.ULTRA_CLEAN
                particleDensity = ParticleDensity.P50
                textureCompression = TextureCompression.PERFORMANCE
                crispTextures = false
            }
            GraphicsPreset.BALANCED -> {
                perfBoost = true
                worldScale = WorldScaleMode.DYNAMIC
                graphicsTier = GraphicsTier.AUTO
                shaderQuality = ShaderQualityMode.MOBILE
                renderResolution = ResolutionOption.NATIVE
                blurQuality = BlurQuality.FAST_BG
                bloomQuality = BloomQuality.FAST
                filmGrain = FilmGrainMode.CLEAN
                particleDensity = ParticleDensity.P100
                textureCompression = TextureCompression.BALANCED
                crispTextures = false
            }
            GraphicsPreset.QUALITY -> {
                perfBoost = true
                worldScale = WorldScaleMode.P100
                graphicsTier = GraphicsTier.MEDIUM
                shaderQuality = ShaderQualityMode.MOBILE
                renderResolution = ResolutionOption.NATIVE
                blurQuality = BlurQuality.REDUCED
                bloomQuality = BloomQuality.FAST
                filmGrain = FilmGrainMode.CLEAN
                particleDensity = ParticleDensity.P100
                textureCompression = TextureCompression.QUALITY
                crispTextures = true
            }
            GraphicsPreset.ORIGINAL -> {
                perfBoost = false
                worldScale = WorldScaleMode.P100
                graphicsTier = GraphicsTier.HIGH
                shaderQuality = ShaderQualityMode.HIGH
                renderResolution = ResolutionOption.NATIVE
                blurQuality = BlurQuality.FULL
                bloomQuality = BloomQuality.FULL
                filmGrain = FilmGrainMode.DEFAULT
                particleDensity = ParticleDensity.P100
                textureCompression = TextureCompression.QUALITY
                crispTextures = false
            }
            GraphicsPreset.CUSTOM -> Unit
        }
    }

    var bloomQuality: BloomQuality
        get() = BloomQuality.fromKey(prefs.getString(KEY_BLOOM_QUALITY, BloomQuality.FAST.key))
        set(value) { prefs.edit().putString(KEY_BLOOM_QUALITY, value.key).apply() }

    var filmGrain: FilmGrainMode
        get() = FilmGrainMode.fromKey(prefs.getString(KEY_FILM_GRAIN, FilmGrainMode.CLEAN.key))
        set(value) { prefs.edit().putString(KEY_FILM_GRAIN, value.key).apply() }

    var particleDensity: ParticleDensity
        get() = ParticleDensity.fromPct(prefs.getInt(KEY_PARTICLE_DENSITY, 100))
        set(value) { prefs.edit().putInt(KEY_PARTICLE_DENSITY, value.pct).apply() }

    var visualMode: VisualMode
        get() = VisualMode.fromKey(prefs.getString(KEY_VISUAL_MODE, VisualMode.CLASSIC.key))
        set(value) { prefs.edit().putString(KEY_VISUAL_MODE, value.key).apply() }

    var crispTextures: Boolean
        get() = prefs.getBoolean(KEY_CRISP_TEXTURES, false)
        set(value) { prefs.edit().putBoolean(KEY_CRISP_TEXTURES, value).apply() }

    private fun parseKv(file: File): Map<String, String> =
        if (!file.isFile) emptyMap()
        else file.readLines().mapNotNull { line ->
            val idx = line.indexOf('=')
            if (idx <= 0) null else line.substring(0, idx).trim() to line.substring(idx + 1).trim()
        }.toMap()

    fun importInGameOverrides(context: Context): Boolean {
        val dir = context.getExternalFilesDir(null) ?: return false
        val ov = File(dir, "in-game-overrides.txt")
        if (!ov.isFile) return false
        return try {
            val map = parseKv(ov)
            map[KEY_GRAPHICS_PRESET]?.let { graphicsPreset = GraphicsPreset.fromKey(it) }
            map[KEY_WORLD_SCALE]?.let { worldScale = WorldScaleMode.fromKey(it) }
            map[KEY_VISUAL_MODE]?.let { visualMode = VisualMode.fromKey(it) }
            map[KEY_GRAPHICS_TIER]?.let { graphicsTier = GraphicsTier.fromKey(it) }
            map[KEY_BLUR_QUALITY]?.let { blurQuality = BlurQuality.fromKey(it) }
            map[KEY_BLOOM_QUALITY]?.let { bloomQuality = BloomQuality.fromKey(it) }
            map[KEY_FILM_GRAIN]?.let { filmGrain = FilmGrainMode.fromKey(it) }
            map[KEY_PARTICLE_DENSITY]?.toIntOrNull()?.let { particleDensity = ParticleDensity.fromPct(it) }
            map[KEY_SHADER_QUALITY]?.let { shaderQuality = ShaderQualityMode.fromKey(it) }
            val po = map[KEY_PERF_OVERLAY]?.equals("true", ignoreCase = true)
            val pm = map[KEY_PERF_OVERLAY_MODE]
            if (po != null) {
                perfOverlayMode = when {
                    !po -> PerfOverlayMode.OFF
                    pm == MODE_MINIMAL -> PerfOverlayMode.MINIMAL
                    else -> PerfOverlayMode.DETAILED
                }
            }
            ov.delete()
            LauncherLog.log("imported in-game video settings overrides into launcher prefs")
            true
        } catch (t: Throwable) {
            LauncherLog.log("could not import in-game overrides", t)
            false
        }
    }

    fun exportForGame(context: Context) {
        importInGameOverrides(context)
        val dir = context.getExternalFilesDir(null) ?: return
        val preserveKeys = setOf(KEY_PERF_LOG, "debug_probes")
        val preserved = runCatching {
            parseKv(File(dir, "game-settings.txt")).filterKeys { it in preserveKeys }
        }.getOrNull().orEmpty()
        val text = buildString {
            val perf = perfOverlayMode
            append(KEY_PERF_OVERLAY).append('=').append(perf != PerfOverlayMode.OFF).append('\n')
            append(KEY_PERF_OVERLAY_MODE).append('=')
                .append(if (perf == PerfOverlayMode.MINIMAL) MODE_MINIMAL else MODE_DETAILED).append('\n')
            for ((k, v) in preserved) {
                append(k).append('=').append(v).append('\n')
            }
            append(KEY_SKIP_INTRO).append('=').append(skipIntro).append('\n')
            append(KEY_DUAL_SCREEN).append('=').append(dualScreen).append('\n')
            append(KEY_SHOW_TOP_HUD).append('=').append(showTopHud).append('\n')
            append(KEY_WIDE_ASPECT).append('=').append(wideAspect).append('\n')
            append(KEY_DIRECT_PRESENT).append('=').append(directPresent).append('\n')
            append(KEY_PERF_BOOST).append('=').append(perfBoost).append('\n')
            append(KEY_GRAPHICS_PRESET).append('=').append(graphicsPreset.key).append('\n')
            append(KEY_WORLD_SCALE).append('=').append(worldScale.key).append('\n')
            append(KEY_SHADER_QUALITY).append('=').append(shaderQuality.key).append('\n')
            append(KEY_GRAPHICS_TIER).append('=').append(graphicsTier.key).append('\n')
            if (targetFps.fps > 0) append(KEY_TARGET_FPS).append('=').append(targetFps.fps).append('\n')
            if (renderResolution.shortSide > 0) append(KEY_RENDER_SHORT_SIDE).append('=').append(renderResolution.shortSide).append('\n')
            append(KEY_BLUR_QUALITY).append('=').append(blurQuality.key).append('\n')
            append(KEY_BLOOM_QUALITY).append('=').append(bloomQuality.key).append('\n')
            append(KEY_FILM_GRAIN).append('=').append(filmGrain.key).append('\n')
            append(KEY_PARTICLE_DENSITY).append('=').append(particleDensity.pct).append('\n')
            append(KEY_VISUAL_MODE).append('=').append(visualMode.key).append('\n')
            append(KEY_CRISP_TEXTURES).append('=').append(crispTextures).append('\n')
            append(KEY_LOCAL_SAVE_SYNC).append('=').append(localSaveSync).append('\n')
        }
        try {
            val out = File(dir, "game-settings.txt")
            val tmp = File(dir, "game-settings.txt.part")
            tmp.writeText(text)
            if (!tmp.renameTo(out)) {
                tmp.delete()
                throw java.io.IOException("rename to $out")
            }
            LauncherLog.log("settings for the game: ${text.replace('\n', ' ').trim()}")
        } catch (t: Throwable) {
            // Not fatal: the patches fall back to defaults, which is the
            // behaviour the game had before any of this existed.
            LauncherLog.log("could not write the game's settings", t)
        }
    }

    private companion object {
        const val PREFS_NAME = "launcher_settings"
        const val KEY_AUTO_LAUNCH = "auto_launch"
        const val KEY_AUTO_PULL = "auto_pull"
        const val KEY_AUTO_PUSH = "auto_push"
        const val KEY_LOCAL_SAVE_SYNC = "local_save_sync"
        const val KEY_PERF_OVERLAY = "perf_overlay"
        const val KEY_PERF_OVERLAY_MODE = "perf_overlay_mode"
        const val KEY_PERF_LOG = "perf_log"
        const val MODE_MINIMAL = "minimal"
        const val MODE_DETAILED = "detailed"
        const val KEY_SKIP_INTRO = "skip_intro"
        const val KEY_DUAL_SCREEN = "dualscreen_enabled"
        const val KEY_SHOW_TOP_HUD = "dualscreen_show_top_hud"
        const val KEY_WIDE_ASPECT = "wide_aspect"
        const val KEY_DIRECT_PRESENT = "direct_present"
        const val KEY_PORTING_PROFILE = "porting_profile"
        const val KEY_PERF_BOOST = "perf_boost"
        const val KEY_GRAPHICS_PRESET = "graphics_preset"
        const val KEY_WORLD_SCALE = "world_scale"
        const val KEY_SHADER_QUALITY = "shader_quality"
        const val KEY_GRAPHICS_TIER = "graphics_tier"
        const val KEY_TEXTURE_COMPRESSION = "texture_compression"
        const val KEY_TARGET_FPS = "target_fps"
        const val KEY_RENDER_SHORT_SIDE = "render_short_side"
        const val KEY_BLUR_QUALITY = "blur_quality"
        const val KEY_BLOOM_QUALITY = "bloom_quality"
        const val KEY_FILM_GRAIN = "film_grain"
        const val KEY_PARTICLE_DENSITY = "particle_density"
        const val KEY_VISUAL_MODE = "visual_mode"
        const val KEY_CRISP_TEXTURES = "crisp_textures"
    }
}
