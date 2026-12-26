package dev.fokuroru.reader

import android.os.Handler
import android.os.Looper
import java.util.concurrent.CopyOnWriteArrayList

/** In-process notices the foreground activity forwards to the web page. */
object Events {
    private val downloads = CopyOnWriteArrayList<() -> Unit>()
    private val synced = CopyOnWriteArrayList<(String) -> Unit>()
    private val main = Handler(Looper.getMainLooper())

    fun onDownloadsChanged(listener: () -> Unit): () -> Unit {
        downloads += listener
        return { downloads -= listener }
    }

    fun onSynced(listener: (String) -> Unit): () -> Unit {
        synced += listener
        return { synced -= listener }
    }

    /** Reading kept on the device reached the server; [unlocked] is the JSON list of achievements it earned. */
    fun synced(unlocked: String) {
        main.post { synced.forEach { it(unlocked) } }
    }

    fun downloadsChanged() {
        main.post { downloads.forEach { it() } }
    }
}
