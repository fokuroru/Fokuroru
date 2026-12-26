package dev.fokuroru.reader.web

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import dev.fokuroru.reader.Prefs
import dev.fokuroru.reader.data.Covers
import dev.fokuroru.reader.data.Previews
import dev.fokuroru.reader.data.Profiles
import dev.fokuroru.reader.data.State
import dev.fokuroru.reader.data.Store
import dev.fokuroru.reader.net.Api
import dev.fokuroru.reader.net.Gateway
import dev.fokuroru.reader.net.HttpStatusException
import dev.fokuroru.reader.net.ServerState
import dev.fokuroru.reader.work.ProgressSync
import org.json.JSONArray
import org.json.JSONObject
import org.json.JSONTokener
import java.io.ByteArrayInputStream
import java.io.File
import java.io.FileInputStream
import java.io.IOException
import java.security.MessageDigest
import java.util.concurrent.Callable
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ExecutionException
import java.util.concurrent.Executors
import java.util.concurrent.Future
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException

/**
 * Answers the web reader's requests from disk when it can, so downloaded chapters open with no
 * network and no change to the web code.
 *
 * Pages come from storage whenever the chapter is saved, online or not. The manifest and a short list
 * of small JSON reads are passed through the app's own connection and remembered; when the server
 * can't be reached, or takes too long, the last good copy is served instead.
 */
class Offline(private val context: Context) {
    private val api = Api(context)
    private val prefs = Prefs(context)
    private val store = Store.get(context)
    private val shell = Shell(context, api)
    private val stashDir = File(Profiles.activeDir(context), "stash").apply { mkdirs() }

    @Volatile private var reachableAt = 0L
    @Volatile private var state = ServerState.OK

    /** When a real request last failed: the next few seconds go straight to the saved copy instead of waiting out another timeout. */
    @Volatile private var failedAt = 0L

    /** When an answer last kept the page waiting too long: for a while after, saved copies are shown without waiting. */
    @Volatile private var slowAt = 0L

    private val network = Executors.newCachedThreadPool()
    private val inFlight = ConcurrentHashMap<String, Pending>()
    private val lateAt = ConcurrentHashMap<String, Long>()

    /** Told when the page is showing a saved copy that the server has since brought up to date. */
    var onStale: (() -> Unit)? = null

    /** Told when a page needs the server's sign-in state and neither the server nor a saved copy can give it. */
    var onUnavailable: (() -> Unit)? = null

    fun gatewayLoginUrl(): String? = api.gatewayLogin

    /** Told whenever the server's state changes, from whichever thread noticed. */
    var onState: ((ServerState) -> Unit)? = null

    /** Set when the person asked to sign in again: the next page load must go to the network, not the saved copy. */
    @Volatile private var forceNetwork = false

    /** [navigation]: the request loads a page. Set by hand for a service worker, whose requests never say so. */
    fun intercept(request: WebResourceRequest, navigation: Boolean = request.isForMainFrame): WebResourceResponse? {
        if (request.method != "GET") return null
        val uri = request.url
        val server = android.net.Uri.parse(api.base)
        if (uri.host != server.host || uri.port != server.port) return null

        val path = uri.path ?: return null
        val answer = when (val route = Routes.parse(path)) {
            is Route.Page -> page(route)
            is Route.Manifest -> manifest(route)
            is Route.Cover -> cover(route)
            Route.PreviewList -> previewList()
            is Route.PreviewSnapshot -> previewSnapshot(route)
            is Route.PreviewPage -> previewPage(route)
            Route.Stashed -> stashed(request)
            null -> shellFile(path, navigation)
        }
        // In offline mode the web view must not reach for the network either.
        return answer ?: if (prefs.offlineMode) json(503, "{\"error\":\"offline\"}".toByteArray()) else null
    }

    /** Build files come from disk once kept; a navigation with no server falls back to the saved entry page. */
    private fun shellFile(path: String, navigation: Boolean): WebResourceResponse? {
        if (path.startsWith("/assets/")) {
            // Not fetched here on a miss: the web view's own loader is much faster on a cold start, and
            // refreshShell() fills the cache once the page is up.
            return shell.asset(path)
        }
        if (navigation) reachableAt = 0
        val isPage = navigation && !path.startsWith("/api/") && !path.substringAfterLast('/').contains('.')
        // The saved entry page opens at once whatever the server is doing; refreshShell() brings it up to date afterwards.
        if (isPage && shell.hasIndex() && !forceNetwork) return shell.index()
        return null
    }

    /** Keeps the web app's files fresh; cheap when nothing changed. */
    fun refreshShell(): Boolean = serverReachable() && shell.refresh()

    fun isOnline(): Boolean {
        if (prefs.offlineMode) return false
        val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val caps = cm.getNetworkCapabilities(cm.activeNetwork) ?: return false
        return caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) ||
            caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
            caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
    }

    /** Cached for a few seconds: the reader asks for a dozen things at once. */
    @Synchronized
    fun probeState(): ServerState {
        if (prefs.offlineMode) {
            setState(ServerState.UNREACHABLE)
            return state
        }
        val now = System.currentTimeMillis()
        // A bad answer is rechecked soon: signing in at a gateway changes it within seconds.
        if (now - reachableAt < if (state == ServerState.OK) 8_000 else 1_500) return state
        reachableAt = now
        setState(if (isOnline()) api.probe() else ServerState.UNREACHABLE)
        return state
    }

    fun serverReachable(): Boolean = probeState() == ServerState.OK

    private fun setState(next: ServerState) {
        if (state == next) return
        state = next
        onState?.invoke(next)
    }

    /** What the last probe found, without probing. The activity probes again every minute while it is on screen. */
    fun knownUnreachable(): Boolean = prefs.offlineMode || !isOnline() || state != ServerState.OK

    fun forgetReachability() {
        reachableAt = 0
        failedAt = 0
        slowAt = 0
    }

    /** The person is about to sign in at the gateway's page: let that load through, not the saved copy. */
    fun signInAgain() {
        forceNetwork = true
        reachableAt = 0
        failedAt = 0
    }

    /** Back on the server's own page after signing in. */
    fun signedIn() {
        forceNetwork = false
        reachableAt = 0
    }

    private fun page(route: Route.Page): WebResourceResponse? {
        if (!store.hasChapter(route.chapterId)) return null
        val file = store.pageFile(route.chapterId, route.page)
        if (!file.isFile) return null
        return WebResourceResponse(sniff(file), null, 200, "OK", mapOf("Cache-Control" to "private, max-age=31536000"), FileInputStream(file))
    }

    private fun manifest(route: Route.Manifest): WebResourceResponse? {
        // Saved chapters are local-first: the server is only asked about chapters that aren't downloaded.
        val saved = store.get(route.chapterId)?.takeIf { it.state == State.DONE && it.manifest != null }
        val queued = store.queuedProgressFor(route.chapterId)
        // Not saved, but read here moments ago: the server may not have that page yet.
        if (saved == null && queued == null) return null

        val json = try {
            JSONObject(saved?.manifest ?: api.getText("/api/v1/reader/chapter/${route.chapterId}"))
        } catch (_: IOException) {
            return null
        }
        val page = queued?.page ?: saved!!.lastPage
        val completed = queued?.completed ?: saved!!.completed
        json.put("resumePage", if (completed) 0 else page)
        json.put("completed", completed)
        // Neighbours are only readable offline when they are saved too.
        if (knownUnreachable()) for (key in listOf("previousChapterId", "nextChapterId")) {
            val id = json.optInt(key, -1)
            if (id > 0 && !store.hasChapter(id)) {
                json.put(key, JSONObject.NULL)
                if (key == "nextChapterId") {
                    json.put("nextChapterLabel", JSONObject.NULL)
                    json.put("nextChapterNumber", JSONObject.NULL)
                }
            }
        }
        return json(200, json.toString().toByteArray())
    }

    /** Pages of a saved preview come from the device whatever the connection, like saved chapters. */
    private fun previewPage(route: Route.PreviewPage): WebResourceResponse? {
        val file = Previews.pageFile(context, route.providerId, route.page)
        if (!file.isFile) return null
        return WebResourceResponse(sniff(file), null, 200, "OK", mapOf("Cache-Control" to "private, max-age=3600"), FileInputStream(file))
    }

    /** With the server away, the saved snapshot stands in; online the server answers so the viewer is registered. */
    private fun previewSnapshot(route: Route.PreviewSnapshot): WebResourceResponse? {
        val file = Previews.snapshotFile(context, route.providerId)
        if (!file.isFile || serverReachable()) return null
        return json(200, file.readBytes())
    }

    private fun previewList(): WebResourceResponse? {
        val file = Previews.cardsFile(context)
        if (!file.isFile || serverReachable()) return null
        return json(200, file.readBytes())
    }

    private class Answer(val status: Int, val message: String, val type: String, val bytes: ByteArray)

    private class Pending {
        lateinit var answer: Future<Answer>

        /** The page was given the saved copy instead of waiting any longer. */
        @Volatile var overtaken = false
    }

    private fun stashed(request: WebResourceRequest): WebResourceResponse? {
        val path = request.url.path.orEmpty()
        val key = key(path + "?" + (request.url.query ?: ""))
        val file = File(stashDir, key)
        val now = System.currentTimeMillis()

        // The page was just told to ask again because this answer came in late: hand it over, don't start another wait.
        if (file.isFile && now - (lateAt[key] ?: 0) < LATE_IS_FRESH) return json(200, file.readBytes())

        // Tried whenever there is a network, not only after a probe passed: a slow first connection can fail
        // a short probe while the real request would have gone through, and that must not look like offline.
        if (!prefs.offlineMode && isOnline() && now - failedAt > RETRY_AFTER_FAILURE) {
            val pending = inFlight.computeIfAbsent(key) { ask(it, request, file) }
            val patience = when {
                !file.isFile -> NO_COPY_PATIENCE
                now - slowAt < RETRY_AFTER_FAILURE -> 0L
                else -> PATIENCE
            }
            try {
                val answer = pending.answer.get(patience, TimeUnit.MILLISECONDS)
                // An error from the server is passed on only when there is nothing better to show.
                if (answer.status < 500 || !file.isFile) {
                    return WebResourceResponse(
                        answer.type, "utf-8", answer.status, answer.message,
                        mapOf("Cache-Control" to "no-store"), ByteArrayInputStream(answer.bytes),
                    )
                }
            } catch (_: TimeoutException) {
                pending.overtaken = true
                if (patience == PATIENCE) slowAt = now
            } catch (_: ExecutionException) {
            }
        }
        val away = knownUnreachable() || System.currentTimeMillis() - failedAt < RETRY_AFTER_FAILURE
        // Reading done here since the last answer is only known here, so the kept copy would point at the wrong chapter.
        if (away && path == "/api/v1/home/reading") OfflineHome.answer(path, store)?.let { return json(200, it) }
        if (file.isFile) return json(200, if (away) savedOnly(path, file.readBytes()) else file.readBytes())
        // Nothing to boot the page from: the server's anonymous start-up answer is the same for everyone, so
        // a stand-in lets the page start, and the missing sign-in state is then reported rather than guessed.
        if (path == "/initialize.json") return json(200, OFFLINE_INITIALIZE.toByteArray())
        OfflineHome.answer(path, store)?.let { return json(200, it) }
        if (path == "/api/v1/auth/me") onUnavailable?.invoke()
        return json(503, "{\"error\":\"offline\"}".toByteArray())
    }

    private fun ask(key: String, request: WebResourceRequest, file: File) = Pending().also { pending ->
        pending.answer = network.submit(
            Callable {
                try {
                    val answer = fetch(request, file)
                    if (pending.overtaken && answer.status in 200..299) {
                        lateAt[key] = System.currentTimeMillis()
                        onStale?.invoke()
                    }
                    answer
                } catch (e: IOException) {
                    failedAt = System.currentTimeMillis()
                    network.execute(::recheck)
                    throw e
                } finally {
                    inFlight.remove(key)
                }
            },
        )
    }

    /** One dropped request is not an absent server: a probe decides, and when it passes the page asks again. */
    private fun recheck() {
        reachableAt = 0
        if (probeState() != ServerState.OK) return
        failedAt = 0
        onStale?.invoke()
    }

    private fun fetch(request: WebResourceRequest, file: File): Answer {
        val headers = request.requestHeaders.filterKeys { name -> FORWARD_BLOCKED.none { it.equals(name, true) } }
        val path = request.url.path
        val asked = System.currentTimeMillis()
        val waiting = store.pendingChapterIds()
        val conn = api.open(request.url.toString().removePrefix(api.base), "GET", null, headers)
        conn.connectTimeout = 4_000
        conn.readTimeout = 8_000
        try {
            api.keepCookies(conn)
            val status = Gateway.status(conn)
            val type = conn.contentType?.substringBefore(';') ?: "application/json"
            val location = conn.getHeaderField("Location")
            val host = Gateway.hostOf(api.base)
            val login = conn.getHeaderField("x-tinyauth-location")
            // None of these is the server's own answer, so none may replace or clear what was kept.
            if ((status in 300..399 && Gateway.leavesHost(location, host)) || (status == 401 && login != null) ||
                (status in 200..299 && type.contains("html", true))
            ) {
                throw IOException("gateway")
            }
            if (status in 502..504 || (status == 404 && !type.contains("json", true))) throw HttpStatusException(status)
            failedAt = 0
            if (status == 401) stashDir.listFiles()?.forEach { it.delete() }
            val stream = if (status in 200..299) conn.inputStream else conn.errorStream
            val bytes = stream?.use { it.readBytes() } ?: ByteArray(0)
            if (status in 200..299) {
                reachableAt = System.currentTimeMillis()
                setState(ServerState.OK)
                val part = File(stashDir, file.name + "." + System.nanoTime() + ".part")
                part.writeBytes(bytes)
                part.renameTo(file)
                if (path == "/api/v1/auth/me") rememberUser(bytes)
                // The page asks for this after marking chapters read or unread, so saved copies follow at once.
                SERIES_PROGRESS.matchEntire(path.orEmpty())?.let {
                    runCatching { ProgressSync.apply(store, it.groupValues[1].toInt(), JSONArray(String(bytes)), asked, waiting) }
                }
            }
            return Answer(status, conn.responseMessage?.ifEmpty { null } ?: "OK", type, bytes)
        } finally {
            conn.disconnect()
        }
    }

    /** A saved cover is used before asking the server; a series without one falls through to the network. */
    private fun cover(route: Route.Cover): WebResourceResponse? {
        val file = Covers.file(context, route.seriesId)
        if (!file.isFile) return null
        return WebResourceResponse("image/jpeg", null, 200, "OK", mapOf("Cache-Control" to "private, max-age=86400"), FileInputStream(file))
    }

    /** Without the server only saved series can be opened, so lists drop the rest and the page looks the same, just shorter. */
    private fun savedOnly(path: String?, bytes: ByteArray): ByteArray = try {
        val ids = store.all().filter { it.state == State.DONE }.map { it.seriesId }.toSet()
        val root = JSONTokener(String(bytes)).nextValue()
        keepSaved(root, ids, path == "/api/v1/series")
        root.toString().toByteArray()
    } catch (_: Exception) {
        bytes
    }

    /** Drops list entries whose `seriesId` (or, for the library list itself, `id`) is not saved. */
    private fun keepSaved(node: Any?, ids: Set<Int>, top: Boolean) {
        when (node) {
            is JSONObject -> node.keys().forEach { keepSaved(node.opt(it), ids, false) }
            is JSONArray -> {
                for (i in node.length() - 1 downTo 0) {
                    val item = node.opt(i)
                    val key = if (top) "id" else "seriesId"
                    if (item is JSONObject && item.has(key) && item.optInt(key, -1) !in ids) node.remove(i) else keepSaved(item, ids, false)
                }
            }
        }
    }

    /** The account name goes into the profile list, so two accounts on one server can be told apart. */
    private fun rememberUser(body: ByteArray) {
        val name = try {
            JSONObject(String(body)).optString("userName")
        } catch (_: Exception) {
            ""
        }
        if (name.isNotEmpty()) Profiles.rememberUser(context, name)
    }

    private fun json(status: Int, body: ByteArray) = WebResourceResponse(
        "application/json", "utf-8", status, if (status == 200) "OK" else "Service Unavailable",
        mapOf("Cache-Control" to "no-store"), ByteArrayInputStream(body),
    )

    private fun key(value: String): String =
        MessageDigest.getInstance("SHA-1").digest(value.toByteArray()).joinToString("") { "%02x".format(it) }

    private fun sniff(file: File): String {
        val head = ByteArray(12)
        val n = file.inputStream().use { it.read(head) }
        fun starts(vararg b: Int) = n >= b.size && b.indices.all { head[it] == b[it].toByte() }
        return when {
            starts(0x89, 0x50, 0x4E, 0x47) -> "image/png"
            starts(0x47, 0x49, 0x46) -> "image/gif"
            starts(0x52, 0x49, 0x46, 0x46) && n >= 12 && head[8] == 'W'.code.toByte() -> "image/webp"
            starts(0x00, 0x00, 0x00) && n >= 12 && head[4] == 'f'.code.toByte() -> "image/avif"
            else -> "image/jpeg"
        }
    }

    private companion object {
        const val RETRY_AFTER_FAILURE = 20_000L

        /** How long the page waits for the server when there is a saved copy to show, and when there is none. */
        const val PATIENCE = 1_500L
        const val NO_COPY_PATIENCE = 15_000L
        const val LATE_IS_FRESH = 10_000L
        val SERIES_PROGRESS = Regex("^/api/v1/reader/series/(\\d+)/progress$")
        val FORWARD_BLOCKED = listOf("Cookie", "Host", "Connection", "Accept-Encoding", "Content-Length")
        const val OFFLINE_INITIALIZE =
            "{\"apiRoot\":\"/api/v1\",\"version\":\"offline\",\"setupNeeded\":false," +
                "\"oidc\":{\"enabled\":false,\"displayName\":\"\",\"localLoginRestricted\":false}}"
    }
}
