package dev.fokuroru.reader.work

import android.content.Context
import androidx.work.Constraints
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.Worker
import androidx.work.WorkerParameters
import androidx.work.WorkManager
import dev.fokuroru.reader.Events
import dev.fokuroru.reader.data.MergedProgress
import dev.fokuroru.reader.data.ProgressMerge
import dev.fokuroru.reader.data.Store
import dev.fokuroru.reader.net.Api
import dev.fokuroru.reader.net.HttpStatusException
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.time.Instant
import java.time.LocalDateTime
import java.time.ZoneOffset
import java.util.concurrent.locks.ReentrantLock

object ProgressSync {
    private const val THREADS = 4

    /** Reading this recent is being sent as it happens, so nothing newer can be on the server. */
    private const val LIVE_MS = 10_000L

    /** Runs [work] for every item a few at a time, so a library of many series is not asked about one by one. Stops early once [work] returns false. */
    private fun <T> eachParallel(items: List<T>, work: (T) -> Boolean) {
        if (items.isEmpty()) return
        val pool = java.util.concurrent.Executors.newFixedThreadPool(minOf(THREADS, items.size))
        val stop = java.util.concurrent.atomic.AtomicBoolean(false)
        try {
            items.map { item -> pool.submit { if (!stop.get() && !work(item)) stop.set(true) } }.forEach { it.get() }
        } finally {
            pool.shutdown()
        }
    }

    private val flushing = ReentrantLock()

    /** Sends the reading kept on this device. Returns true when nothing is left waiting. */
    fun flush(context: Context): Boolean {
        // Two at once would count the same reading time twice; the one running also picks up later rows.
        if (!flushing.tryLock()) return false
        val unlocked = JSONArray()
        var sent = false
        try {
            val store = Store.get(context)
            val api = Api(context)
            val refused = HashSet<Long>()
            while (true) {
                val waiting = store.queuedProgress().filter { it.id !in refused }
                if (waiting.isEmpty()) return refused.isEmpty()
                for (entry in ProgressMerge.merge(waiting)) {
                    try {
                        val earned = JSONObject(send(api, entry, newerPage(api, store, entry))).optJSONArray("unlocked")
                        for (i in 0 until (earned?.length() ?: 0)) unlocked.put(earned!!.get(i))
                        store.removeQueued(entry.ids)
                        sent = true
                    } catch (e: HttpStatusException) {
                        // Only a chapter the server no longer has is dropped; anything else is kept and tried again later.
                        if (e.gone) store.removeQueued(entry.ids) else if (e.status in 400..499) refused += entry.ids else return false
                    }
                }
            }
        } catch (_: IOException) {
            return false
        } finally {
            flushing.unlock()
            if (sent) Events.synced(unlocked.toString())
        }
    }

    private fun send(api: Api, entry: MergedProgress, page: Int?): String {
        val path = "/api/v1/reader/chapter/${entry.chapterId}/progress"
        val body = JSONObject()
            .put("pageIndex", page ?: entry.page)
            .put("seconds", entry.seconds)
            .put("final", entry.final)
        if (entry.completed) body.put("completed", true)
        return try {
            api.putJson(path, body)
        } catch (e: HttpStatusException) {
            if (e.status != 400) throw e
            // The antiforgery token goes stale over a long time offline; any GET brings a new one.
            api.getText("/api/v1/auth/me")
            api.putJson(path, body)
        }
    }

    /** The server's page when the chapter was read further on another device after this reading, which must not be undone. */
    private fun newerPage(api: Api, store: Store, entry: MergedProgress): Int? {
        if (System.currentTimeMillis() - entry.at < LIVE_MS) return null
        val seriesId = store.get(entry.chapterId)?.seriesId?.takeIf { it > 0 } ?: return null
        val rows = api.getArray("/api/v1/reader/series/$seriesId/progress")
        return (0 until rows.length()).map { rows.getJSONObject(it) }
            .firstOrNull { it.getInt("chapterId") == entry.chapterId && parseTime(it.optString("updatedAt")) > entry.at }
            ?.optInt("pageIndex")
    }

    /** Pulls read state for saved chapters, so reading done elsewhere is respected. */
    fun pull(context: Context) {
        val store = Store.get(context)
        val api = Api(context)
        eachParallel(store.all().filter { it.state == "done" }.map { it.seriesId }.distinct()) { seriesId ->
            try {
                val asked = System.currentTimeMillis()
                val waiting = store.pendingChapterIds()
                apply(store, seriesId, api.getArray("/api/v1/reader/series/$seriesId/progress"), asked, waiting)
                true
            } catch (_: IOException) {
                false
            }
        }
    }

    /** Takes over the server's read state of a series, as it was at [asked]. Reading not sent by then ([waiting]) or since is kept. */
    fun apply(store: Store, seriesId: Int, rows: JSONArray, asked: Long, waiting: Set<Int>) {
        val pending = waiting + store.pendingChapterIds()
        val known = HashSet<Int>()
        for (i in 0 until rows.length()) {
            val row = rows.getJSONObject(i)
            val id = row.getInt("chapterId")
            known += id
            if (id in pending) continue
            store.applyServerProgress(
                id,
                row.optInt("pageIndex"),
                row.optBoolean("completed") && row.isNull("unreadAt"),
                parseTime(row.optString("updatedAt")),
            )
        }
        // A chapter the server has nothing on is unread there.
        store.all().filter { it.seriesId == seriesId && it.state == "done" && it.chapterId !in known && it.chapterId !in pending && it.readAt < asked }
            .forEach { store.resetProgress(it.chapterId) }
    }

    /**
     * Drops chapters whose file is gone from the server, so the phone matches the library. Chapters still
     * waiting or failed go too: they can never download, and would keep a series listed with nothing to open.
     */
    fun prune(context: Context) {
        val store = Store.get(context)
        val api = Api(context)
        val known = store.all().filter { it.seriesId > 0 }
        val pending = store.pendingChapterIds()
        eachParallel(known.map { it.seriesId }.distinct()) { seriesId ->
            val onServer = try {
                val rows = api.getArray("/api/v1/chapter?seriesId=$seriesId")
                (0 until rows.length()).map { rows.getJSONObject(it) }.filter { it.optBoolean("hasFile") }.map { it.getInt("id") }.toSet()
            } catch (e: HttpStatusException) {
                // The series itself is gone; any other failure says nothing about the files.
                if (e.gone) emptySet() else return@eachParallel false
            } catch (_: IOException) {
                return@eachParallel false
            }
            known.filter { it.seriesId == seriesId && it.chapterId !in onServer && it.chapterId !in pending }.forEach {
                DownloadWorker.cancel(context, it.chapterId)
                store.delete(it.chapterId)
            }
            true
        }
    }

    fun parseTime(text: String): Long = try {
        if (text.isEmpty()) 0 else if (text.endsWith("Z") || text.contains('+')) Instant.parse(text).toEpochMilli()
        else LocalDateTime.parse(text).toInstant(ZoneOffset.UTC).toEpochMilli()
    } catch (_: Exception) {
        0
    }

    fun schedule(context: Context) {
        val request = OneTimeWorkRequestBuilder<FlushWorker>()
            .setConstraints(Constraints.Builder().setRequiredNetworkType(NetworkType.CONNECTED).build())
            .build()
        WorkManager.getInstance(context).enqueueUniqueWork("flush-progress", ExistingWorkPolicy.REPLACE, request)
    }
}

class FlushWorker(context: Context, params: WorkerParameters) : Worker(context, params) {
    override fun doWork(): Result {
        val done = ProgressSync.flush(applicationContext)
        Events.downloadsChanged()
        return if (done) Result.success() else Result.retry()
    }
}
