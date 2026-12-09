// LocalSaveSync — three-way hash-tracked mirror between the game's private save
// folder (<externalFilesDir>/default) and /storage/emulated/0/Documents/SilksongSaves
// so Syncthing or other sync apps can sync saves without root or Shizuku.
//
// Silksong keeps reading/writing its normal app-private SaveDir during play,
// preventing mid-save collisions with background sync apps. A cross-process
// FileChannel lock serializes :launcher and the main GameActivity process,
// unique `.syncthing.*.tmp` temp names + fd.sync() prevent partial/colliding
// writes, and a SHA-256 sync manifest prevents FUSE setLastModified() failures
// or clock skew from silently rolling back newer saves.

package dev.silksong.launcher

import android.content.Context
import android.os.Environment
import android.os.Process
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.RandomAccessFile
import java.security.MessageDigest

object LocalSaveSync {

    private const val DIR_NAME = "SilksongSaves"
    private const val LOCK_FILE = ".local-save-sync.lock"
    private const val STATE_FILE = ".local-save-sync.state"

    @Suppress("DEPRECATION")
    @JvmStatic
    fun externalDir(): File = File(
        Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOCUMENTS),
        DIR_NAME,
    )

    /**
     * Two-way sync right before the game launches:
     * Pulls newer/changed saves from Documents/SilksongSaves into SaveDir (with
     * backups) and pushes newer/changed internal saves out.
     */
    @JvmStatic
    fun syncBeforeGame(context: Context) {
        sync(context.applicationContext, allowPull = true)
    }

    /**
     * One-way push after the game pauses/exits (or right after a Steam Cloud pull):
     * Copies changed/newer internal saves out to Documents/SilksongSaves.
     * Never overwrites internal saves while the game process may still be alive.
     */
    @JvmStatic
    fun syncAfterGame(context: Context) {
        sync(context.applicationContext, allowPull = false)
    }

    @Synchronized
    private fun sync(context: Context, allowPull: Boolean) {
        if (!DepotLocation.hasPermission(context)) {
            LauncherLog.log("LocalSaveSync: skipped (storage permission not granted)")
            return
        }
        try {
            val internal = SaveDir.of(context)
            val external = externalDir()
            if (!internal.isDirectory) internal.mkdirs()
            if (!external.isDirectory && !external.mkdirs()) {
                LauncherLog.log("LocalSaveSync: could not create ${external.absolutePath}")
                return
            }

            // Cross-process lock: GameActivity (main process) and LauncherActivity
            // (:launcher) can trigger sync concurrently during activity transitions.
            RandomAccessFile(File(internal, LOCK_FILE), "rw").use { raf ->
                raf.channel.lock().use {
                    syncLocked(internal, external, allowPull)
                }
            }
        } catch (t: Throwable) {
            LauncherLog.log("LocalSaveSync: failed", t)
        }
    }

    private fun syncLocked(internal: File, external: File, allowPull: Boolean) {
        val stateFile = File(internal, STATE_FILE)
        val base = loadState(stateFile)
        val nextBase = base.toMutableMap()
        val bakInt = File(internal, ".pre-sync-bak")
        val bakExt = File(internal, ".pre-sync-bak-ext")
        val bakDel = File(internal, ".pre-sync-bak-deleted")

        val intMap = collectFiles(internal)
        val extMap = collectFiles(external)
        var pulled = 0
        var pushed = 0
        var deleted = 0

        for (rel in (intMap.keys + extMap.keys).sorted()) {
            val intF = intMap[rel]
            val extF = extMap[rel]
            val baseH = base[rel]
            val intH = intF?.takeIf { it.length() > 0L }?.let(::sha256)
            val extH = extF?.takeIf { it.length() > 0L }?.let(::sha256)

            when {
                intF != null && extF != null && intH != null && extH != null -> {
                    when {
                        intH == extH -> nextBase[rel] = intH
                        baseH != null && intH == baseH && extH != baseH -> {
                            // Only external changed since last sync.
                            if (allowPull && copyAtomic(extF, intF, bakInt, rel)) {
                                nextBase[rel] = extH
                                pulled++
                            }
                        }
                        baseH != null && extH == baseH && intH != baseH -> {
                            // Only internal changed since last sync.
                            if (copyAtomic(intF, extF, bakExt, rel)) {
                                nextBase[rel] = intH
                                pushed++
                            }
                        }
                        else -> {
                            // Both changed or first-time unseen mismatch: newer mtime wins,
                            // backing up the overwritten side so nothing is ever lost.
                            if (allowPull && extF.lastModified() > intF.lastModified()) {
                                if (copyAtomic(extF, intF, bakInt, rel)) {
                                    nextBase[rel] = extH
                                    pulled++
                                }
                            } else if (intF.lastModified() >= extF.lastModified()) {
                                if (copyAtomic(intF, extF, bakExt, rel)) {
                                    nextBase[rel] = intH
                                    pushed++
                                }
                            }
                        }
                    }
                }
                intF != null && intH != null && extF == null -> {
                    if (baseH != null && baseH == intH) {
                        // Previously synced, untouched internally, deleted externally.
                        // When !allowPull, defer deletion to syncBeforeGame rather than resurrecting it.
                        if (allowPull) {
                            backupFile(intF, bakDel, rel)
                            if (intF.delete()) {
                                nextBase.remove(rel)
                                deleted++
                            }
                        }
                    } else if (copyAtomic(intF, File(external, rel), bakExt, rel)) {
                        nextBase[rel] = intH
                        pushed++
                    }
                }
                extF != null && extH != null && intF == null -> {
                    if (baseH != null && baseH == extH) {
                        // Previously synced, untouched externally, deleted internally.
                        backupFile(extF, bakDel, rel)
                        if (extF.delete()) {
                            nextBase.remove(rel)
                            deleted++
                        }
                    } else if (allowPull && copyAtomic(extF, File(internal, rel), bakInt, rel)) {
                        nextBase[rel] = extH
                        pulled++
                    }
                }
            }
        }

        // Prune manifest entries that no longer exist on either side.
        val present = intMap.keys + extMap.keys
        nextBase.keys.retainAll(present)
        if (nextBase != base) saveState(stateFile, nextBase)

        if (pulled > 0 || pushed > 0 || deleted > 0) {
            LauncherLog.log("LocalSaveSync: pulled=$pulled pushed=$pushed deleted=$deleted (${external.absolutePath})")
        }
    }

    private fun collectFiles(root: File): Map<String, File> {
        val out = LinkedHashMap<String, File>()
        for (f in root.listFiles().orEmpty()) {
            if (f.isFile && isEligibleFile(f.name)) {
                out[f.name] = f
            } else if (f.isDirectory && isRestorePointsDir(f.name)) {
                for (sub in f.listFiles().orEmpty()) {
                    if (sub.isFile && isEligibleFile(sub.name)) {
                        out["${f.name}/${sub.name}"] = sub
                    }
                }
            }
        }
        return out
    }

    private fun isRestorePointsDir(name: String): Boolean =
        name.startsWith("Restore_Points") && name.length <= 20 && !name.startsWith(".")

    private fun isEligibleFile(name: String): Boolean {
        if (name.startsWith(".") || name.endsWith(".new") || name.endsWith(".tmp") || name.endsWith(".part")) {
            return false
        }
        if (name.contains("sync-conflict", ignoreCase = true)) return false
        return name == "shared.dat" ||
            name == "shared.dat.bak" ||
            (name.endsWith(".dat") && name.contains("restoreData", ignoreCase = true)) ||
            (name.startsWith("user") && (name.endsWith(".dat") || name.contains(".dat.bak")))
    }

    private fun sha256(file: File): String {
        val md = MessageDigest.getInstance("SHA-256")
        val buf = ByteArray(16384)
        FileInputStream(file).use { input ->
            while (true) {
                val n = input.read(buf)
                if (n <= 0) break
                md.update(buf, 0, n)
            }
        }
        return md.digest().joinToString("") { "%02x".format(it) }
    }

    private fun loadState(file: File): Map<String, String> =
        if (!file.isFile) emptyMap()
        else runCatching {
            file.readLines().mapNotNull { line ->
                val eq = line.indexOf('=')
                if (eq <= 0) null else line.substring(0, eq) to line.substring(eq + 1)
            }.toMap()
        }.getOrDefault(emptyMap())

    private fun saveState(file: File, map: Map<String, String>) {
        val tmp = File(file.parentFile ?: return, "${file.name}.${Process.myPid()}.tmp")
        try {
            FileOutputStream(tmp).use { out ->
                val text = map.entries.sortedBy { it.key }.joinToString("\n") { "${it.key}=${it.value}" }
                out.write(text.toByteArray(Charsets.UTF_8))
                out.fd.sync()
            }
            if (!tmp.renameTo(file)) {
                file.delete()
                if (!tmp.renameTo(file)) tmp.delete()
            }
        } catch (_: Throwable) {
            tmp.delete()
        }
    }

    private fun backupFile(src: File, backupDir: File, relPath: String) {
        if (!src.isFile || src.length() <= 0L) return
        runCatching {
            val out = File(backupDir, relPath)
            out.parentFile?.mkdirs()
            src.copyTo(out, overwrite = true)
        }
    }

    private fun copyAtomic(src: File, dst: File, backupDir: File, relPath: String): Boolean {
        val parent = dst.parentFile ?: return false
        if (!parent.isDirectory && !parent.mkdirs()) return false
        if (dst.isFile && dst.length() > 0L) backupFile(dst, backupDir, relPath)

        // Unique temp matching Syncthing's built-in ignored `.syncthing.*.tmp` pattern.
        val tag = "${Process.myPid()}-${System.nanoTime()}"
        val tmp = File(parent, ".syncthing.${dst.name}.silksong-$tag.tmp")
        return try {
            FileInputStream(src).use { input ->
                FileOutputStream(tmp).use { output ->
                    input.copyTo(output, 16384)
                    output.fd.sync()
                }
            }
            if (!tmp.renameTo(dst)) {
                if (dst.exists()) {
                    val old = File(parent, ".syncthing.${dst.name}.old-$tag.tmp")
                    if (!dst.renameTo(old)) {
                        tmp.delete()
                        return false
                    }
                    if (!tmp.renameTo(dst)) {
                        old.renameTo(dst)
                        tmp.delete()
                        return false
                    }
                    old.delete()
                } else {
                    tmp.delete()
                    return false
                }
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
