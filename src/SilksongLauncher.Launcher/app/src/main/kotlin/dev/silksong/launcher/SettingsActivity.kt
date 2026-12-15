// SettingsActivity — a tiny standalone Activity for the launcher's
// user-tweakable behaviour flags. Currently:
//
//   Launch game when the app opens — opening the app from its icon
//     runs the Launch button's flow straight away (auto-pull included).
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

    private companion object {
        private const val REQ_LOCAL_SAVE_SYNC = 42
    }

    private lateinit var settings: SettingsStore
    private lateinit var swLocalSaveSync: Switch
    private lateinit var btnClearCache: Button
    private val refreshSpinners = mutableListOf<() -> Unit>()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_settings)
        settings = SettingsStore(this)
        settings.importInGameOverrides(this)

        fun bindSwitch(id: Int, initial: Boolean, logMsg: (Boolean) -> String, onToggle: (Boolean) -> Unit): Switch =
            findViewById<Switch>(id).apply {
                isChecked = initial
                setOnCheckedChangeListener { _, checked ->
                    onToggle(checked)
                    LauncherLog.log(logMsg(checked))
                }
            }

        fun <T : Enum<T>> bindSpinner(
            id: Int, arrayRes: Int, getter: () -> T, values: Array<T>, label: String, onPick: (T) -> Unit,
        ) {
            val sp: Spinner = findViewById(id)
            sp.adapter = ArrayAdapter.createFromResource(
                this, arrayRes, R.layout.settings_spinner_item,
            ).apply { setDropDownViewResource(R.layout.settings_spinner_dropdown_item) }
            var selected = getter()
            sp.setSelection(selected.ordinal, false)
            refreshSpinners += {
                val cur = getter()
                if (cur != selected) {
                    selected = cur
                    sp.setSelection(cur.ordinal, false)
                }
            }
            sp.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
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

        bindSwitch(R.id.sw_auto_launch, settings.autoLaunch,
            { "Settings: launch game when the app opens → $it" }) { settings.autoLaunch = it }

        bindSwitch(R.id.sw_auto_pull, settings.autoPull, { "Settings: auto-pull → $it" }) { settings.autoPull = it }
        bindSwitch(R.id.sw_auto_push, settings.autoPush, { "Settings: auto-push → $it" }) { settings.autoPush = it }
        swLocalSaveSync = bindSwitch(R.id.sw_local_save_sync,
            settings.localSaveSync && DepotLocation.hasPermission(this),
            { "Settings: external save folder sync → $it" }) { checked ->
            if (!checked) {
                settings.localSaveSync = false
            } else if (DepotLocation.hasPermission(this)) {
                settings.localSaveSync = true
                val appCtx = applicationContext
                Thread({ LocalSaveSync.syncBeforeGame(appCtx) }, "local-save-sync").start()
            } else {
                requestPermissions(DepotLocation.PERMISSIONS, REQ_LOCAL_SAVE_SYNC)
            }
        }
        bindSwitch(R.id.sw_skip_intro, settings.skipIntro,
            { "Settings: skip intro → $it (takes effect on next game launch)" }) { settings.skipIntro = it }
        val swShowTopHud = bindSwitch(R.id.sw_show_top_hud, settings.showTopHud,
            { "Settings: show health HUD on top screen → $it (takes effect on next game launch)" }) { settings.showTopHud = it }
        val swDualScreen = bindSwitch(R.id.sw_dual_screen, settings.dualScreen,
            { "Settings: dual screen → $it (next game launch; requires DualScreen build)" }) {
            settings.dualScreen = it
            swShowTopHud.isEnabled = it
        }
        swShowTopHud.isEnabled = swDualScreen.isChecked
        bindSwitch(R.id.sw_wide_aspect, settings.wideAspect,
            { "Settings: unlock aspect ratio → $it (takes effect on next game launch)" }) { settings.wideAspect = it }
        bindSwitch(R.id.sw_direct_present, settings.directPresent,
            { "Settings: direct present → $it (takes effect on next game launch)" }) { settings.directPresent = it }
        bindSwitch(R.id.sw_perf_boost, settings.perfBoost,
            { "Settings: 90 FPS booster → $it (next launch)" }) { settings.perfBoost = it }
        bindSwitch(R.id.sw_crisp_textures, settings.crispTextures,
            { "Settings: crisp 2D artwork → $it (next launch)" }) { settings.crispTextures = it }

        bindSpinner(R.id.sp_perf_overlay, R.array.settings_perf_overlay_modes, { settings.perfOverlayMode },
            SettingsStore.PerfOverlayMode.values(), "perf overlay") { settings.perfOverlayMode = it }
        bindSpinner(R.id.sp_visual_mode, R.array.settings_visual_modes, { settings.visualMode },
            SettingsStore.VisualMode.values(), "visual mode") { settings.visualMode = it }
        bindSpinner(R.id.sp_world_scale, R.array.settings_world_scale_modes, { settings.worldScale },
            SettingsStore.WorldScaleMode.values(), "world scale") { settings.worldScale = it }
        bindSpinner(R.id.sp_shader_quality, R.array.settings_shader_quality_modes, { settings.shaderQuality },
            SettingsStore.ShaderQualityMode.values(), "shader quality") { settings.shaderQuality = it }
        bindSpinner(R.id.sp_target_fps, R.array.settings_target_fps_modes, { settings.targetFps },
            SettingsStore.TargetFpsOption.values(), "target FPS") { settings.targetFps = it }
        bindSpinner(R.id.sp_resolution, R.array.settings_resolution_modes, { settings.renderResolution },
            SettingsStore.ResolutionOption.values(), "render resolution") { settings.renderResolution = it }
        bindSpinner(R.id.sp_blur_quality, R.array.settings_blur_modes, { settings.blurQuality },
            SettingsStore.BlurQuality.values(), "blur quality") { settings.blurQuality = it }
        bindSpinner(R.id.sp_bloom_quality, R.array.settings_bloom_modes, { settings.bloomQuality },
            SettingsStore.BloomQuality.values(), "bloom quality") { settings.bloomQuality = it }
        bindSpinner(R.id.sp_film_grain, R.array.settings_film_grain_modes, { settings.filmGrain },
            SettingsStore.FilmGrainMode.values(), "film grain") { settings.filmGrain = it }
        bindSpinner(R.id.sp_particle_density, R.array.settings_particle_modes, { settings.particleDensity },
            SettingsStore.ParticleDensity.values(), "particle density") { settings.particleDensity = it }
        bindSpinner(R.id.sp_porting_profile, R.array.settings_porting_profiles, { settings.portingProfile },
            SettingsStore.PortingProfile.values(), "porting profile") { settings.portingProfile = it }

        findViewById<Button>(R.id.btn_settings_back).setOnClickListener { finish() }

        val btnClearBuild: Button = findViewById(R.id.btn_clear_build)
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

        btnClearCache = findViewById(R.id.btn_clear_cache)
        btnClearCache.setOnClickListener { confirmClearCache() }
        refreshClearCache()
    }

    private fun refreshClearCache() {
        btnClearCache.isEnabled = BuildReset.hasCache(this)
        btnClearCache.alpha = if (btnClearCache.isEnabled) 1f else 0.4f
    }

    private fun confirmClearCache() {
        AlertDialog.Builder(this)
            .setTitle(R.string.settings_clear_cache_title)
            .setMessage(R.string.settings_clear_cache_message)
            .setNegativeButton(R.string.settings_cancel, null)
            .setPositiveButton(R.string.settings_clear_cache_confirm) { _, _ -> clearCache() }
            .show()
    }

    private fun clearCache() {
        val progress = AlertDialog.Builder(this)
            .setMessage(getString(R.string.settings_clear_cache_working))
            .setCancelable(false)
            .show()

        Thread({
            val result = runCatching { BuildReset.clearCache(this) }
            result.exceptionOrNull()?.let { LauncherLog.log("could not clear the build cache", it) }
            runOnUiThread {
                runCatching { progress.dismiss() }
                if (isFinishing || isDestroyed) return@runOnUiThread
                refreshClearCache()
                val message = result.fold(
                    { getString(R.string.settings_clear_cache_done, (it / 1024 / 1024).toInt()) },
                    { getString(R.string.settings_clear_cache_failed, it.message ?: it.javaClass.simpleName) },
                )
                AlertDialog.Builder(this)
                    .setMessage(message)
                    .setPositiveButton(android.R.string.ok, null)
                    .show()
            }
        }, "clear-cache").start()
    }

    override fun onResume() {
        super.onResume()
        if (settings.importInGameOverrides(this)) refreshSpinners.forEach { it() }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode != REQ_LOCAL_SAVE_SYNC) return
        if (DepotLocation.hasPermission(this)) {
            settings.localSaveSync = true
            val appCtx = applicationContext
            Thread({ LocalSaveSync.syncBeforeGame(appCtx) }, "local-save-sync").start()
        } else {
            settings.localSaveSync = false
            swLocalSaveSync.isChecked = false
            LauncherLog.log("Settings: external save folder sync denied (storage permission required)")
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
        ResetDialog.show(this) { removeGameFiles -> clearBuild(removeGameFiles) }
    }

    private fun clearBuild(removeGameFiles: Boolean) {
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
                BuildReset.clear(this, removeGameFiles)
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
