// LocalSaveSync — two-way mirror between the game's private save folder
// (<externalFilesDir>/default) and a user-accessible public folder
// (/storage/emulated/0/Documents/SilksongSaves) so Syncthing, FolderSync,
// or USB file managers can sync saves without root or Shizuku.
//
// Silksong still reads/writes its normal app-private save dir during play,
// preventing mid-save collisions with background sync apps. Writes into the
// public folder use Syncthing's built-in ignored temp prefix (.syncthing.*.tmp)
// and atomic rename so Syncthing never observes a half-written file.

package dev.silksong.launcher

import android.content.Context
import android.os.Environment
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream

object LocalSaveSync {

    private const val DIR_NAME = "SilksongSaves"

    @Suppress("DEPRECATION")
    @JvmStatic
    fun externalDir(): File = File(
        Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOCUMENTS),
        DIR_NAME,
    )

    /**
     * Two-way sync right before the game launches:
     * - Pulls newer saves from Documents/SilksongSaves into SaveDir (with a safety backup).
     * - Seeds/pushes newer internal saves out to Documents/SilksongSaves.
     */
    @JvmStatic
    fun syncBeforeGame(context: Context) {
        sync(context, allowPull = true)
    }

    /**
     * One-way push after the game pauses/exits:
     * Copies any changed/newer internal saves out to Documents/SilksongSaves.
     * Never overwrites internal saves while the game process may still be alive.
     */
    @JvmStatic
    fun syncAfterGame(context: Context) {
        sync(context, allowPull = false)
    }

    @Synchronized
    private fun sync(context: Context, allowPull: Boolean) {
        if (!DepotLocation.hasPermission(context)) return
        try {
            val internal = SaveDir.of(context)
            val external = externalDir()
            if (!internal.isDirectory) internal.mkdirs()
            if (!external.isDirectory && !external.mkdirs()) {
                LauncherLog.log("LocalSaveSync: could not create ${external.absolutePath}")
                return
            }
            var pulled = 0
            var pushed = 0

            val (p1, u1) = syncDir(internal, external, allowPull, isRestoreDir = false)
            pulled += p1
            pushed += u1

            val subNames = listOf(internal, external)
                .flatMap { it.listFiles().orEmpty().toList() }
                .filter { it.isDirectory && isRestorePointsDir(it.name) }
                .map { it.name }
                .toSet()
            for (sub in subNames) {
                val (p2, u2) = syncDir(File(internal, sub), File(external, sub), allowPull, isRestoreDir = true)
                pulled += p2
                pushed += u2
            }

            if (pulled > 0 || pushed > 0) {
                LauncherLog.log("LocalSaveSync: pulled=$pulled pushed=$pushed (${external.absolutePath})")
            }
        } catch (t: Throwable) {
            LauncherLog.log("LocalSaveSync: failed", t)
        }
    }

    private fun syncDir(
        internal: File,
        external: File,
        allowPull: Boolean,
        isRestoreDir: Boolean,
    ): Pair<Int, Int> {
        val intFiles = internal.listFiles().orEmpty()
            .filter { it.isFile && isEligibleFile(it.name, isRestoreDir) }
            .associateBy { it.name }
        val extFiles = external.listFiles().orEmpty()
            .filter { it.isFile && isEligibleFile(it.name, isRestoreDir) }
            .associateBy { it.name }

        var pulled = 0
        var pushed = 0
        for (name in (intFiles.keys + extFiles.keys)) {
            val intF = intFiles[name]
            val extF = extFiles[name]
            when {
                intF == null && extF != null -> {
                    if (allowPull && extF.length() > 0L) {
                        if (copyAtomic(extF, File(internal, name), backupDir = null)) pulled++
                    }
                }
                extF == null && intF != null -> {
                    if (intF.length() > 0L) {
                        if (copyAtomic(intF, File(external, name), backupDir = null)) pushed++
                    }
                }
                intF != null && extF != null -> {
                    if (filesEqual(intF, extF)) continue
                    val extM = extF.lastModified()
                    val intM = intF.lastModified()
                    if (allowPull && extM > intM && extF.length() > 0L) {
                        val bak = if (!isRestoreDir) File(internal, ".pre-sync-bak") else null
                        if (copyAtomic(extF, intF, backupDir = bak)) pulled++
                    } else if (intM > extM && intF.length() > 0L) {
                        if (copyAtomic(intF, extF, backupDir = null)) pushed++
                    }
                }
            }
        }
        return pulled to pushed
    }

    private fun isRestorePointsDir(name: String): Boolean =
        name.startsWith("Restore_Points") && name.length <= 20 && !name.startsWith(".")

    private fun isEligibleFile(name: String, isRestoreDir: Boolean): Boolean {
        if (name.startsWith(".") || name.endsWith(".new") || name.endsWith(".tmp") || name.endsWith(".part")) {
            return false
        }
        if (name.contains("sync-conflict", ignoreCase = true)) return false
        return if (isRestoreDir) {
            name.endsWith(".dat") && name.contains("restoreData", ignoreCase = true)
        } else {
            name == "shared.dat" ||
                name == "shared.dat.bak" ||
                (name.startsWith("user") && (name.endsWith(".dat") || name.contains(".dat.bak")))
        }
    }

    private fun filesEqual(a: File, b: File): Boolean {
        if (a.length() != b.length()) return false
        val bufA = ByteArray(16384)
        val bufB = ByteArray(16384)
        return FileInputStream(a).use { ia ->
            FileInputStream(b).use { ib ->
                while (true) {
                    val na = ia.read(bufA)
                    val nb = ib.read(bufB)
                    if (na != nb) return false
                    if (na <= 0) return true
                    for (i in 0 until na) if (bufA[i] != bufB[i]) return false
                }
                @Suppress("UNREACHABLE_CODE")
                true
            }
        }
    }

    private fun copyAtomic(src: File, dst: File, backupDir: File?): Boolean {
        val parent = dst.parentFile ?: return false
        if (!parent.isDirectory && !parent.mkdirs()) return false
        if (backupDir != null && dst.isFile && dst.length() > 0L) {
            runCatching {
                backupDir.mkdirs()
                dst.copyTo(File(backupDir, dst.name), overwrite = true)
            }
        }
        // Syncthing ignores `.syncthing.*.tmp` automatically without needing .stignore.
        val tmp = File(parent, ".syncthing.${dst.name}.tmp")
        return try {
            FileInputStream(src).use { input ->
                FileOutputStream(tmp).use { output -> input.copyTo(output, 16384) }
            }
            if (dst.exists() && !tmp.renameTo(dst)) {
                dst.delete()
                if (!tmp.renameTo(dst)) {
                    tmp.delete()
                    return false
                }
            } else if (!dst.exists() && !tmp.renameTo(dst)) {
                tmp.delete()
                return false
            }
            dst.setLastModified(src.lastModified())
            true
        } catch (t: Throwable) {
            tmp.delete()
            LauncherLog.log("LocalSaveSync: failed copying ${src.name}", t)
            false
        }
    }
}
