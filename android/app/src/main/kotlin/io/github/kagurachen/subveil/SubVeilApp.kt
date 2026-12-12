package io.github.kagurachen.subveil

import android.app.Application
import io.github.kagurachen.subveil.core.SubVeilStore
import java.io.File
import java.io.PrintWriter
import java.io.StringWriter

class SubVeilApp : Application() {

    override fun onCreate() {
        super.onCreate()
        SubVeilStore.init(this)
        installCrashRecorder()
    }

    private fun installCrashRecorder() {
        val prev = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { thread, throwable ->
            try {
                val sw = StringWriter()
                PrintWriter(sw).use { pw ->
                    pw.println("Thread: ${thread.name}")
                    throwable.printStackTrace(pw)
                }
                crashLogFile(this).writeText(sw.toString())
            } catch (_: Throwable) {
            }
            prev?.uncaughtException(thread, throwable)
        }
    }

    companion object {
        fun crashLogFile(context: android.content.Context): File =
            File(context.filesDir, "last_crash.txt")

        fun readAndClearCrashLog(context: android.content.Context): String {
            val f = crashLogFile(context)
            if (!f.exists()) return ""
            return try {
                val txt = f.readText()
                f.delete()
                txt
            } catch (_: Throwable) {
                ""
            }
        }
    }
}
