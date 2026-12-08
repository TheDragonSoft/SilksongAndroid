package dev.silksong.launcher

import android.content.Context
import android.os.Environment
import java.io.File

object ToolCache {

    @Suppress("DEPRECATION")
    private fun cacheDir(): File = File(
        Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
        "SilksongToolCache",
    )

    private fun runTar(vararg args: String): Pair<Int, String> {
        val proc = ProcessBuilder("/system/bin/tar", *args).redirectErrorStream(true).start()
        val out = proc.inputStream.bufferedReader().use { it.readText() }.trim()
        return proc.waitFor() to out
    }

    fun restore(context: Context, key: String, targetDir: File): Boolean {
        val dir = cacheDir()
        val tar = File(dir, "$key.tar")
        val parent = targetDir.parentFile ?: return false
        if (!DepotLocation.hasPermission(context) || !tar.isFile || !File(dir, "$key.ok").isFile) return false
        val stage = File(parent, ".${targetDir.name}.restore")
        return try {
            stage.deleteRecursively()
            stage.mkdirs()
            val (code, out) = runTar("-xf", tar.absolutePath, "-C", stage.absolutePath)
            if (code != 0) {
                stage.deleteRecursively()
                LauncherLog.log("ToolCache: restore $key failed (exit $code): $out")
                return false
            }
            targetDir.deleteRecursively()
            if (stage.renameTo(targetDir)) { LauncherLog.log("ToolCache: restored $key"); true }
            else { stage.deleteRecursively(); LauncherLog.log("ToolCache: restore $key swap failed"); false }
        } catch (e: Exception) {
            stage.deleteRecursively()
            LauncherLog.log("ToolCache: restore $key error: ${e.message}")
            false
        }
    }

    fun save(context: Context, key: String, sourceDir: File) {
        val dir = cacheDir()
        val ok = File(dir, "$key.ok")
        if (!DepotLocation.hasPermission(context) || ok.exists() || !sourceDir.isDirectory) return
        val tar = File(dir, "$key.tar")
        val part = File(dir, "$key.tar.part")
        try {
            dir.mkdirs()
            val (code, out) = runTar("-cf", part.absolutePath, "-C", sourceDir.absolutePath, ".")
            if (code != 0) {
                part.delete()
                LauncherLog.log("ToolCache: save $key failed (exit $code): $out")
                return
            }
            if (tar.exists()) tar.delete()
            if (!part.renameTo(tar)) {
                part.delete()
                LauncherLog.log("ToolCache: save $key rename failed")
                return
            }
            ok.writeText("ok\n")
            LauncherLog.log("ToolCache: saved $key")
        } catch (e: Exception) {
            part.delete()
            LauncherLog.log("ToolCache: save $key error: ${e.message}")
        }
    }
}
