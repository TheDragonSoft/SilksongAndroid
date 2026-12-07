// SettingsActivity — a tiny standalone Activity for the launcher's
// user-tweakable behaviour flags. Currently:
//
//   Auto-pull before game launch — when enabled AND a Steam token is
//     on file, tapping Launch runs a pull FIRST and only then starts
//     the game, so the player always boots on their freshest cloud
//     save — the same model Steam uses. analyzePull downloads files
//     where cloud is strictly newer; if a local save is newer than the
//     cloud, the conflict dialog asks the user to keep local or keep
//     remote (or cancel, which aborts the launch).
//
//   Auto-push on game exit — when enabled AND a Steam token is on
//     file, the launcher runs a `safe push` the next time it gains
//     focus after the user returned from playing the game. A conflict
//     (cloud newer than local) raises the same keep-local / keep-remote
//     dialog as the manual Push button; Cancel aborts, nothing uploads.
//
//   Perf overlay — dropdown for the in-game OnGUI HUD: off, minimal
//     (FPS only) or detailed.
//
// All toggles default to OFF so the launcher behaves identically to
// the manual-button-only baseline until the user opts in. Persisted
// via SettingsStore (SharedPreferences).

package dev.silksong.launcher

import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.os.Bundle
import android.view.View
import android.widget.AdapterView
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.Spinner
import android.widget.Switch

class SettingsActivity : Activity() {

    private lateinit var settings: SettingsStore
    private lateinit var swAutoPull: Switch
    private lateinit var swAutoPush: Switch
    private lateinit var spPerfOverlay: Spinner
    private lateinit var swSkipIntro: Switch
    private lateinit var swDualScreen: Switch
    private lateinit var swShowTopHud: Switch
    private lateinit var swWideAspect: Switch
    private lateinit var swDirectPresent: Switch
    private lateinit var btnClearBuild: Button

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_settings)
        settings = SettingsStore(this)
        settings.importInGameOverrides(this)

        swAutoPull = findViewById(R.id.sw_auto_pull)
        swAutoPush = findViewById(R.id.sw_auto_push)
        spPerfOverlay = findViewById(R.id.sp_perf_overlay)
        swSkipIntro = findViewById(R.id.sw_skip_intro)
        swDualScreen = findViewById(R.id.sw_dual_screen)
        swShowTopHud = findViewById(R.id.sw_show_top_hud)
        swWideAspect = findViewById(R.id.sw_wide_aspect)
        swDirectPresent = findViewById(R.id.sw_direct_present)

        val btnBack: Button = findViewById(R.id.btn_settings_back)

        swAutoPull.isChecked = settings.autoPull
        swAutoPush.isChecked = settings.autoPush
        spPerfOverlay.adapter = ArrayAdapter.createFromResource(
            this, R.array.settings_perf_overlay_modes, R.layout.settings_spinner_item,
        ).apply { setDropDownViewResource(R.layout.settings_spinner_dropdown_item) }
        spPerfOverlay.setSelection(settings.perfOverlayMode.ordinal, false)
        swSkipIntro.isChecked = settings.skipIntro
        swDualScreen.isChecked = settings.dualScreen
        swShowTopHud.isChecked = settings.showTopHud
        swShowTopHud.isEnabled = swDualScreen.isChecked
        swWideAspect.isChecked = settings.wideAspect
        swDirectPresent.isChecked = settings.directPresent

        // Persist on every toggle — no separate Save button; the
        // settings screen is tiny enough that "click to toggle" is
        // its own commit. setOnCheckedChangeListener fires for the
        // initial isChecked = ... assignment too, so set listeners
        // AFTER seeding the initial state to avoid logging spurious
        // writes.
        swAutoPull.setOnCheckedChangeListener { _, checked ->
            settings.autoPull = checked
            LauncherLog.log("Settings: auto-pull → $checked")
        }
        swAutoPush.setOnCheckedChangeListener { _, checked ->
            settings.autoPush = checked
            LauncherLog.log("Settings: auto-push → $checked")
        }
        spPerfOverlay.setOnItemSelectedListener(object : AdapterView.OnItemSelectedListener {
            override fun onItemSelected(parent: AdapterView<*>, view: View?, position: Int, id: Long) {
                val mode = SettingsStore.PerfOverlayMode.values()[position]
                // Spinner reports its first layout as a selection too.
                if (mode == settings.perfOverlayMode) return
                settings.perfOverlayMode = mode
                LauncherLog.log("Settings: perf overlay → ${mode.name.lowercase()} (takes effect on next game launch)")
            }
            override fun onNothingSelected(parent: AdapterView<*>) {}
        })
        swSkipIntro.setOnCheckedChangeListener { _, checked ->
            settings.skipIntro = checked
            LauncherLog.log("Settings: skip intro → $checked (takes effect on next game launch)")
        }
        swDualScreen.setOnCheckedChangeListener { _, checked ->
            settings.dualScreen = checked
            swShowTopHud.isEnabled = checked
            LauncherLog.log("Settings: dual screen → $checked (next game launch; requires DualScreen build)")
        }
        swShowTopHud.setOnCheckedChangeListener { _, checked ->
            settings.showTopHud = checked
            LauncherLog.log("Settings: show health HUD on top screen → $checked (takes effect on next game launch)")
        }
        swWideAspect.setOnCheckedChangeListener { _, checked ->
            settings.wideAspect = checked
            LauncherLog.log("Settings: unlock aspect ratio → $checked (takes effect on next game launch)")
        }
        swDirectPresent.setOnCheckedChangeListener { _, checked ->
            settings.directPresent = checked
            LauncherLog.log("Settings: direct present → $checked (takes effect on next game launch)")
        }

        // Performance, Visuals & Porting controls
        val swPerfBoost: Switch = findViewById(R.id.sw_perf_boost)
        swPerfBoost.isChecked = settings.perfBoost
        swPerfBoost.setOnCheckedChangeListener { _, checked ->
            settings.perfBoost = checked
            LauncherLog.log("Settings: 90 FPS booster → $checked (next launch)")
        }

        val swCrispTextures: Switch = findViewById(R.id.sw_crisp_textures)
        swCrispTextures.isChecked = settings.crispTextures
        swCrispTextures.setOnCheckedChangeListener { _, checked ->
            settings.crispTextures = checked
            LauncherLog.log("Settings: crisp 2D artwork → $checked (next launch)")
        }

        fun <T : Enum<T>> bindSpinner(id: Int, arrayRes: Int, current: T, values: Array<T>, label: String, onPick: (T) -> Unit) {
            val sp: Spinner = findViewById(id)
            sp.adapter = ArrayAdapter.createFromResource(
                this, arrayRes, R.layout.settings_spinner_item,
            ).apply { setDropDownViewResource(R.layout.settings_spinner_dropdown_item) }
            sp.setSelection(current.ordinal, false)
            sp.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
                var selected = current
                override fun onItemSelected(parent: AdapterView<*>, view: View?, position: Int, id: Long) {
                    val picked = values[position]
                    if (picked == selected) return
                    selected = picked
                    onPick(picked)
                    LauncherLog.log("Settings: $label → ${picked.name.lowercase()}")
                }
                override fun onNothingSelected(parent: AdapterView<*>) {}
            }
        }

        bindSpinner(R.id.sp_visual_mode, R.array.settings_visual_modes, settings.visualMode,
            SettingsStore.VisualMode.values(), "visual mode") { settings.visualMode = it }
        bindSpinner(R.id.sp_world_scale, R.array.settings_world_scale_modes, settings.worldScale,
            SettingsStore.WorldScaleMode.values(), "world scale") { settings.worldScale = it }
        bindSpinner(R.id.sp_shader_quality, R.array.settings_shader_quality_modes, settings.shaderQuality,
            SettingsStore.ShaderQualityMode.values(), "shader quality") { settings.shaderQuality = it }
        bindSpinner(R.id.sp_target_fps, R.array.settings_target_fps_modes, settings.targetFps,
            SettingsStore.TargetFpsOption.values(), "target FPS") { settings.targetFps = it }
        bindSpinner(R.id.sp_resolution, R.array.settings_resolution_modes, settings.renderResolution,
            SettingsStore.ResolutionOption.values(), "render resolution") { settings.renderResolution = it }
        bindSpinner(R.id.sp_blur_quality, R.array.settings_blur_modes, settings.blurQuality,
            SettingsStore.BlurQuality.values(), "blur quality") { settings.blurQuality = it }
        bindSpinner(R.id.sp_bloom_quality, R.array.settings_bloom_modes, settings.bloomQuality,
            SettingsStore.BloomQuality.values(), "bloom quality") { settings.bloomQuality = it }
        bindSpinner(R.id.sp_film_grain, R.array.settings_film_grain_modes, settings.filmGrain,
            SettingsStore.FilmGrainMode.values(), "film grain") { settings.filmGrain = it }
        bindSpinner(R.id.sp_particle_density, R.array.settings_particle_modes, settings.particleDensity,
            SettingsStore.ParticleDensity.values(), "particle density") { settings.particleDensity = it }
        bindSpinner(R.id.sp_porting_profile, R.array.settings_porting_profiles, settings.portingProfile,
            SettingsStore.PortingProfile.values(), "porting profile") { settings.portingProfile = it }

        btnBack.setOnClickListener { finish() }

        btnClearBuild = findViewById(R.id.btn_clear_build)
        btnClearBuild.setOnClickListener { confirmClearBuild() }
        // Offered only when there is a build to clear. A destructive-looking
        // button that does nothing is worse than no button.
        btnClearBuild.isEnabled = BuildReset.hasBuild(this)
        btnClearBuild.alpha = if (btnClearBuild.isEnabled) 1f else 0.4f

        // The same screen the porting flow offers, because the person who
        // needs a log is as likely to have reached this screen as that one.
        findViewById<Button>(R.id.btn_settings_logs).setOnClickListener {
            startActivity(Intent(this, LogActivity::class.java))
        }
    }

    /**
     * Asks first, and says what will and will not survive.
     *
     * The scary half of the sentence is what is kept, not what is deleted:
     * "clear data" on Android means the saves go too, and this is the same
     * words for a very different thing.
     */
    private fun confirmClearBuild() {
        AlertDialog.Builder(this)
            .setTitle(R.string.settings_clear_build_title)
            .setMessage(R.string.settings_clear_build_message)
            .setNegativeButton(R.string.settings_cancel, null)
            .setPositiveButton(R.string.settings_clear_build_confirm) { _, _ -> clearBuild() }
            .show()
    }

    private fun clearBuild() {
        // Gigabytes across thousands of small files, so not on the main
        // thread -- and not cancellable either, because a half-deleted build
        // is the state this exists to get out of.
        val progress = AlertDialog.Builder(this)
            .setMessage(getString(R.string.settings_clear_build_working))
            .setCancelable(false)
            .show()

        Thread({
            var error: Throwable? = null
            try {
                BuildReset.clear(this)
            } catch (t: Throwable) {
                error = t
                LauncherLog.log("could not clear the build", t)
            }
            runOnUiThread {
                runCatching { progress.dismiss() }
                val failure = error
                if (failure != null) {
                    AlertDialog.Builder(this)
                        .setMessage(getString(R.string.settings_clear_build_failed,
                                              failure.message ?: failure.javaClass.simpleName))
                        .setPositiveButton(android.R.string.ok, null)
                        .show()
                    return@runOnUiThread
                }
                startPorting()
            }
        }, "clear-build").start()
    }

    /**
     * Back to the porting screen, with nothing stale behind it.
     *
     * SetupActivity is the app's entry point and works out what to show from
     * what is on disk, which is now "a game that needs building"; its onResume
     * re-reads that, so a reused instance is as correct as a new one.
     *
     * CLEAR_TOP finishes everything above it in the task -- this screen and the
     * launcher behind it, both of which are describing a game that no longer
     * exists -- and SINGLE_TOP delivers to the existing instance rather than
     * stacking a second. finishAffinity is deliberately not used: it would
     * close the task this has just started an activity into.
     */
    private fun startPorting() {
        try {
            startActivity(
                Intent(this, SetupActivity::class.java)
                    .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP),
            )
            finish()
        } catch (t: Throwable) {
            LauncherLog.log("could not open the porting screen: $t")
            finish()
        }
    }
}
