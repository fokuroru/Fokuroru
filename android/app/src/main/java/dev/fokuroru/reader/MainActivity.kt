package dev.fokuroru.reader

import android.annotation.SuppressLint
import android.content.Intent
import android.content.res.Configuration
import android.graphics.Bitmap
import android.graphics.Color
import android.net.ConnectivityManager
import android.net.Network
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.view.InputDevice
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.widget.Toast
import android.view.WindowManager
import android.webkit.CookieManager
import android.webkit.ServiceWorkerClient
import android.webkit.ServiceWorkerController
import android.webkit.ValueCallback
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebView
import android.webkit.WebViewClient
import androidx.activity.OnBackPressedCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.graphics.ColorUtils
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import dev.fokuroru.reader.data.ReadingSnapshot
import dev.fokuroru.reader.data.SavedSeriesGroups
import dev.fokuroru.reader.data.Store
import dev.fokuroru.reader.device.Remote
import dev.fokuroru.reader.input.PadAction
import dev.fokuroru.reader.input.PageTurnMap
import dev.fokuroru.reader.input.Turn
import dev.fokuroru.reader.net.Api
import dev.fokuroru.reader.net.AppUpdate
import dev.fokuroru.reader.net.PairResult
import dev.fokuroru.reader.net.Pairing
import dev.fokuroru.reader.net.Gateway
import dev.fokuroru.reader.net.ServerState
import dev.fokuroru.reader.net.Versions
import dev.fokuroru.reader.ui.DownloadsActivity
import dev.fokuroru.reader.ui.Layouts
import dev.fokuroru.reader.ui.ReaderTools
import dev.fokuroru.reader.ui.SettingsActivity
import dev.fokuroru.reader.ui.ServersActivity
import dev.fokuroru.reader.ui.SeriesDownloadsActivity
import dev.fokuroru.reader.ui.SetupActivity
import dev.fokuroru.reader.data.Profiles
import dev.fokuroru.reader.web.Offline
import dev.fokuroru.reader.web.Routes
import dev.fokuroru.reader.web.WebBridge
import dev.fokuroru.reader.work.ProgressSync
import dev.fokuroru.reader.work.ReadingSync
import org.json.JSONObject
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.concurrent.thread

class MainActivity : AppCompatActivity() {
    private lateinit var prefs: Prefs
    private lateinit var web: WebView
    private lateinit var refresh: androidx.swiperefreshlayout.widget.SwipeRefreshLayout

    /** Set by the page; false while it is scrolled, in the reader, or being dragged on. */
    @Volatile var pullAllowed = true
    private lateinit var root: View
    private lateinit var offlineView: View
    private lateinit var gatewayBanner: View
    private lateinit var versionBanner: View
    private lateinit var versionText: android.widget.TextView
    private lateinit var versionAction: View
    private var offerApk = false
    private var versionDismissed = false
    private lateinit var signInBar: View
    private var loginShown = false
    private var loginCheck = 0

    /** Whether the page has a page-turn listener. An older server's web build has none, and then the keys stay the system's. */
    private var webTurn = false
    private lateinit var offline: Offline
    private var remote: Remote? = null
    private var unsubscribe: (() -> Unit)? = null
    private var fileCallback: ValueCallback<Array<Uri>>? = null
    private var swallowStylus = false
    @Volatile private var lastShellRefresh = 0L
    @Volatile private var lastSavedSync = 0L
    private val syncing = AtomicBoolean(false)
    private var lastPageRefresh = 0L
    private var pageRefreshPending = false
    private var unsubscribeSynced: (() -> Unit)? = null

    /** A server that comes back while the app stays open is noticed here; nothing else would ask. */
    private val tick = object : Runnable {
        override fun run() {
            syncIfReachable()
            web.postDelayed(this, TICK_MS)
        }
    }

    private val networkWatch = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) = changed()

        override fun onLost(network: Network) = changed()

        private fun changed() {
            offline.forgetReachability()
            syncIfReachable()
        }
    }
    private var loadedProfile = -1L
    private var offlineModeSeen = false

    @Volatile private var currentUrl: String? = null
    private var reading = false
    private var pageFailed = false

    private val setup = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        if (prefs.serverUrl != null) start(intent) else finish()
    }

    private val chooser = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        fileCallback?.onReceiveValue(WebChromeClient.FileChooserParams.parseResult(result.resultCode, result.data))
        fileCallback = null
    }

    private val notifications = registerForActivityResult(ActivityResultContracts.RequestPermission()) {}

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = Prefs(this)
        // A fresh install has no server yet; the setup screen opens this one again once there is.
        if (prefs.serverUrl == null) {
            startActivity(Intent(this, SetupActivity::class.java))
            finish()
            return
        }
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_main)
        root = findViewById(R.id.root)
        web = findViewById(R.id.web)
        refresh = findViewById(R.id.refresh)
        refresh.setColorSchemeResources(R.color.brand)
        refresh.setOnChildScrollUpCallback { _, _ -> reading || !pullAllowed || web.scrollY > 0 }
        refresh.setOnRefreshListener {
            offline.forgetReachability()
            pageFailed = false
            web.reload()
            refresh.postDelayed({ refresh.isRefreshing = false }, 6_000)
        }
        offlineView = findViewById(R.id.offline)
        gatewayBanner = findViewById(R.id.gateway_banner)
        versionBanner = findViewById(R.id.version_banner)
        versionText = findViewById(R.id.version_text)
        versionAction = findViewById(R.id.version_action)
        versionText.setOnClickListener {
            versionDismissed = true
            versionBanner.visibility = View.GONE
        }
        versionAction.setOnClickListener { AppUpdate.download(this) }
        signInBar = findViewById(R.id.signin_bar)
        findViewById<View>(R.id.signin_back).setOnClickListener { startActivity(Intent(this, ServersActivity::class.java)) }
        offline = newOffline()
        offlineModeSeen = prefs.offlineMode

        ViewCompat.setOnApplyWindowInsetsListener(root) { view, insets ->
            val cutout = if (reading && prefs.cutout) 0 else WindowInsetsCompat.Type.displayCutout()
            val ime = WindowInsetsCompat.Type.ime()
            val i = insets.getInsets(WindowInsetsCompat.Type.systemBars() or cutout or ime)
            view.setPadding(i.left, i.top, i.right, i.bottom)
            WindowInsetsCompat.CONSUMED
        }

        configureWebView()
        wireOverlay()

        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                when {
                    offlineView.visibility == View.VISIBLE -> finish()
                    web.canGoBack() -> web.goBack()
                    else -> finish()
                }
            }
        })

        remote = Remote(this, { prefs.turnConfig() }, ::turn)
        askForNotifications()

        if (prefs.serverUrl == null) setup.launch(Intent(this, SetupActivity::class.java)) else start(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (prefs.serverUrl != null) start(intent)
    }

    override fun onStart() {
        super.onStart()
        unsubscribe = Events.onDownloadsChanged {
            web.evaluateJavascript("window.dispatchEvent(new Event('maki-native-downloads'))", null)
        }
        unsubscribeSynced = Events.onSynced(::tellPageSynced)
        web.postDelayed(tick, TICK_MS)
        getSystemService(ConnectivityManager::class.java).registerDefaultNetworkCallback(networkWatch)
    }

    override fun onResume() {
        super.onResume()
        followProfile()
        if (prefs.offlineMode != offlineModeSeen) applyOfflineMode()
        applyChrome()
        pushLayout()
        checkServer()
        web.onResume()
    }

    override fun onPause() {
        Profiles.snapshotActive(this)
        val wasReading = reading
        thread {
            Profiles.refreshUser(this)
            // Leaving a chapter moves the place the widgets point at, so they are brought up to date now.
            if (wasReading) runCatching { ReadingSync.refreshSnapshot(this) }
        }
        remote?.setActive(false)
        CookieManager.getInstance().flush()
        web.onPause()
        super.onPause()
    }

    override fun onStop() {
        unsubscribe?.invoke()
        unsubscribe = null
        unsubscribeSynced?.invoke()
        unsubscribeSynced = null
        web.removeCallbacks(tick)
        getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(networkWatch)
        super.onStop()
    }

    override fun onDestroy() {
        remote?.release()
        if (::web.isInitialized) web.destroy()
        super.onDestroy()
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        applyChrome()
        pushLayout()
    }

    // ---- web view ----

    @SuppressLint("SetJavaScriptEnabled")
    private fun configureWebView() {
        CookieManager.getInstance().setAcceptCookie(true)
        if (applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE != 0) {
            WebView.setWebContentsDebuggingEnabled(true)
        }
        web.setBackgroundColor(getColor(R.color.surface_dark))
        with(web.settings) {
            javaScriptEnabled = true
            domStorageEnabled = true
            mediaPlaybackRequiresUserGesture = false
            allowFileAccess = false
            allowContentAccess = false
            setSupportMultipleWindows(false)
            userAgentString = "$userAgentString FokuroruAndroid/${BuildConfig.VERSION_NAME}"
        }
        web.addJavascriptInterface(WebBridge(this), "MakiNative")

        web.webViewClient = object : WebViewClient() {
            override fun shouldInterceptRequest(view: WebView, request: WebResourceRequest): WebResourceResponse? =
                try {
                    offline.intercept(request)
                } catch (_: Exception) {
                    null
                }

            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                val target = request.url
                val server = Uri.parse(prefs.serverUrl ?: return false)
                if (target.host == server.host && target.port == server.port) return false
                val scheme = target.scheme
                if (scheme != "http" && scheme != "https") {
                    runCatching { startActivity(Intent(Intent.ACTION_VIEW, target)) }
                    return true
                }
                // Sign-in providers redirect away and back; a tap on an outside link is the only exit.
                if (!offServer() && request.hasGesture() && !request.isRedirect) {
                    runCatching { startActivity(Intent(Intent.ACTION_VIEW, target)) }
                    return true
                }
                return false
            }

            override fun onPageStarted(view: WebView, url: String, favicon: Bitmap?) {
                // The browser's own error page is a navigation too; it must not clear the failure it reports.
                if (url.startsWith("chrome-error:")) return
                pageFailed = false
                currentUrl = url
                pullAllowed = true
                routeChanged(url)
                view.postDelayed({ matchBarsToPage(); checkServer() }, 400)
            }

            override fun doUpdateVisitedHistory(view: WebView, url: String, isReload: Boolean) {
                if (url.startsWith("chrome-error:")) return
                if (openSavedSeries(url)) return
                currentUrl = url
                routeChanged(url)
            }

            override fun onPageFinished(view: WebView, url: String) {
                if (url.startsWith("chrome-error:")) return
                if (!pageFailed) offlineView.visibility = View.GONE
                refresh.isRefreshing = false
                pushLayout()
                installPullGuard()
                web.evaluateJavascript(QUIET_OFFLINE, null)
                web.evaluateJavascript(OFFLINE_ICON, null)
                matchBarsToPage()
                if (offServer()) {
                    gatewayBanner.visibility = View.GONE
                } else {
                    offline.signedIn()
                    checkServer()
                    refreshShell()
                }
            }

            override fun onReceivedHttpError(view: WebView, request: WebResourceRequest, response: WebResourceResponse) {
                // A gateway's sign-in page often answers 401 or 403; that page is the thing to show.
                if (!request.isForMainFrame || response.statusCode < 400) return
                if (request.url.host != Uri.parse(prefs.serverUrl ?: return).host) return
                // A gateway holding a stale session answers with a bare 401 and names its login page in a header.
                if (response.statusCode == 401) {
                    Gateway.loginUrl(response.responseHeaders, Gateway.hostOf(prefs.serverUrl!!))?.let {
                        offline.signInAgain()
                        view.loadUrl(it)
                        return
                    }
                }
                pageFailed = true
                offlineView.visibility = View.VISIBLE
            }

            override fun onReceivedError(view: WebView, request: WebResourceRequest, error: android.webkit.WebResourceError) {
                if (!request.isForMainFrame) return
                pageFailed = true
                offline.forgetReachability()
                offlineView.visibility = View.VISIBLE
            }
        }

        // A service worker the web app installed earlier sits in front of the web view and would load pages from the network.
        ServiceWorkerController.getInstance().setServiceWorkerClient(object : ServiceWorkerClient() {
            override fun shouldInterceptRequest(request: WebResourceRequest): WebResourceResponse? =
                try {
                    val accept = request.requestHeaders.entries.firstOrNull { it.key.equals("Accept", true) }?.value.orEmpty()
                    offline.intercept(request, navigation = accept.contains("text/html"))
                } catch (_: Exception) {
                    null
                }
        })

        web.webChromeClient = object : WebChromeClient() {
            override fun onShowFileChooser(
                webView: WebView,
                callback: ValueCallback<Array<Uri>>,
                params: FileChooserParams,
            ): Boolean {
                fileCallback?.onReceiveValue(null)
                fileCallback = callback
                return try {
                    chooser.launch(params.createIntent())
                    true
                } catch (_: Exception) {
                    fileCallback = null
                    false
                }
            }
        }
    }

    private fun refreshShell() {
        val now = System.currentTimeMillis()
        if (now - lastShellRefresh < SHELL_REFRESH_MS) return
        lastShellRefresh = now
        thread { if (!runCatching { offline.refreshShell() }.getOrDefault(false)) lastShellRefresh = 0L }
    }

    private fun wireOverlay() {
        findViewById<View>(R.id.gateway_signin).setOnClickListener {
            val base = prefs.serverUrl ?: return@setOnClickListener
            gatewayBanner.visibility = View.GONE
            offline.signInAgain()
            web.loadUrl(offline.gatewayLoginUrl() ?: "$base/")
        }
        findViewById<View>(R.id.offline_retry).setOnClickListener {
            offline.forgetReachability()
            offlineView.visibility = View.GONE
            pageFailed = false
            web.reload()
        }
        findViewById<View>(R.id.offline_downloads).setOnClickListener { openDownloads() }
        findViewById<View>(R.id.offline_change_server).setOnClickListener {
            startActivity(Intent(this, ServersActivity::class.java))
        }
    }

    private fun newOffline() = Offline(this).also { o ->
        o.onState = { state ->
            runOnUiThread {
                updateBanner(state)
                refreshPage()
            }
            if (state == ServerState.OK) syncIfReachable()
        }
        o.onStale = { runOnUiThread { refreshPage() } }
        // The page cannot find out who is signed in and nothing is saved to say: show the offline screen,
        // which points at the chapters on the device, instead of leaving a half-started page.
        o.onUnavailable = { runOnUiThread { offlineView.visibility = View.VISIBLE } }
    }

    /** True while a page from another host is showing: a gateway's sign-in, or a provider it sends you to. */
    private fun offServer(): Boolean {
        val server = Uri.parse(prefs.serverUrl ?: return false)
        val page = Uri.parse(currentUrl ?: return false)
        return page.host != null && page.host != server.host
    }

    /** Offers to sign in again when a gateway is in the way and its page is not already up. */
    private fun updateBanner(state: ServerState) {
        gatewayBanner.visibility = if (state == ServerState.GATEWAY && !offServer()) View.VISIBLE else View.GONE
    }

    /**
     * Names the server on any sign-in page, with a way back to the list. A sign-in page cannot say which
     * server it belongs to, and with several saved the person has to be told.
     */
    private fun updateSignInBar() {
        val profile = Profiles.active(this)
        val gateway = offServer()
        val show = profile != null && !reading && (gateway || loginShown)
        signInBar.visibility = if (show) View.VISIBLE else View.GONE
        if (!show || profile == null) return
        findViewById<android.widget.TextView>(R.id.signin_title).text =
            getString(if (gateway) R.string.signin_gateway_title else R.string.signin_title, profile.title())
        findViewById<android.widget.TextView>(R.id.signin_detail).text =
            getString(R.string.signin_detail, profile.url.substringAfter("://"))
    }

    /** Looks for a sign-in form once the page has had time to draw, which works on any server version. */
    private fun scheduleLoginCheck() {
        val round = ++loginCheck
        for (delay in longArrayOf(400, 1500, 3000, 5000, 8000, 12000, 20000, 30000)) {
            web.postDelayed({
                if (round != loginCheck) return@postDelayed
                web.evaluateJavascript(TURN_PROBE) {
                    val now = it == "true"
                    if (now != webTurn) {
                        webTurn = now
                        applyChrome()
                    }
                }
                web.evaluateJavascript(LOGIN_PROBE) { result ->
                    val found = result == "true"
                    if (found != loginShown) {
                        loginShown = found
                        updateSignInBar()
                    }
                }
            }, delay)
        }
    }

    /** The page shows what was kept while the server was slow or away; have it ask again, at most every half minute. */
    private fun refreshPage() {
        if (pageRefreshPending) return
        pageRefreshPending = true
        val wait = lastPageRefresh + PAGE_REFRESH_MS - System.currentTimeMillis()
        web.postDelayed({
            pageRefreshPending = false
            lastPageRefresh = System.currentTimeMillis()
            tellPageSynced("[]")
        }, wait.coerceIn(1_000L, PAGE_REFRESH_MS))
    }

    private fun tellPageSynced(unlocked: String) =
        web.evaluateJavascript("window.dispatchEvent(new CustomEvent('maki-native-synced',{detail:{unlocked:$unlocked}}))", null)

    private fun syncIfReachable() {
        thread { if (offline.probeState() == ServerState.OK) syncSaved() }
    }

    /** Whenever the server answers: send what was read here at once, and every few minutes do the full pass, downloads included. */
    private fun syncSaved() {
        runCatching { if (Store.get(this).pendingChapterIds().isNotEmpty()) ProgressSync.flush(this) }
        if (System.currentTimeMillis() - lastSavedSync < SAVED_SYNC_MS || !syncing.compareAndSet(false, true)) return
        try {
            if (runCatching { ReadingSync.run(this) }.getOrDefault(false)) lastSavedSync = System.currentTimeMillis()
        } finally {
            syncing.set(false)
        }
    }

    private fun checkServer() {
        thread {
            val state = offline.probeState()
            if (state == ServerState.OK) thread { syncSaved() }
            val pairing = if (state == ServerState.OK) Pairing.completePending(this) else null
            if (pairing == PairResult.Done) runOnUiThread { web.loadUrl("${prefs.serverUrl}/") }
            if (pairing == PairResult.Refused) runOnUiThread { Toast.makeText(this, R.string.pair_refused, Toast.LENGTH_LONG).show() }
            val info = if (state == ServerState.OK) Api(this).serverInfo() else null
            offerApk = info != null && info.apkAvailable && info.appCode != null && info.appCode > BuildConfig.VERSION_CODE &&
                Versions.compare(info.version, BuildConfig.SERVER_VERSION) >= 0
            val message = when {
                info == null -> null
                Versions.compare(info.version, BuildConfig.SERVER_VERSION) < 0 ->
                    getString(R.string.server_too_old, BuildConfig.SERVER_VERSION)
                info.appCode != null && info.appCode > BuildConfig.VERSION_CODE ->
                    getString(R.string.app_too_old, info.appName ?: info.appCode.toString())
                else -> null
            }
            runOnUiThread {
                updateBanner(state)
                versionText.text = message
                versionAction.visibility = if (offerApk) View.VISIBLE else View.GONE
                versionBanner.visibility = if (message != null && !versionDismissed) View.VISIBLE else View.GONE
                showNoticeInFooter(message)
            }
        }
    }

    /** When another profile was made the one in use, point the web view and the offline layer at it. */
    private fun followProfile() {
        val now = Profiles.activeId(this)
        if (loadedProfile == -1L || now == loadedProfile) return
        val base = prefs.serverUrl
        if (base == null) {
            loadedProfile = -1L
            startActivity(Intent(this, SetupActivity::class.java))
            return
        }
        loadedProfile = now
        offline = newOffline()
        lastShellRefresh = 0L
        lastSavedSync = 0L
        offlineView.visibility = View.GONE
        web.clearHistory()
        web.loadUrl("$base/")
    }

    private fun start(intent: Intent?) {
        val base = prefs.serverUrl ?: return
        if (loadedProfile == -1L) loadedProfile = Profiles.activeId(this)
        val action = intent?.action
        intent?.action = null
        if (action == ACTION_CONTINUE || action == ACTION_LATEST) {
            // The saved list can be hours old, so ask the server first, but only for a moment.
            val ask = FutureTask { ReadingSync.refreshSnapshot(this) }
            thread { ask.run() }
            thread {
                val fresh = runCatching { ask.get(CONTINUE_WAIT_MS, TimeUnit.MILLISECONDS) }.getOrNull() ?: ReadingSnapshot.load(this)
                val here = if (action == ACTION_CONTINUE) SavedSeriesGroups.continueChapter(Store.get(this).all(), knownAt(fresh)) else null
                runOnUiThread { if (here != null) web.loadUrl(base + Routes.reader(here)) else open(base, action, null, fresh) }
            }
            return
        }
        open(base, action, intent?.getStringExtra(EXTRA_PATH), ReadingSnapshot.EMPTY)
    }

    private fun open(base: String, action: String?, extraPath: String?, snapshot: ReadingSnapshot) {
        val path = when (action) {
            ACTION_OPEN -> extraPath
            ACTION_CONTINUE -> snapshot.continueTarget()?.let { Routes.reader(it.chapterId) }
            ACTION_LATEST -> snapshot.latest?.let { it.chapterId?.let(Routes::reader) ?: "/series/${it.seriesId}" }
            else -> null
        }
        if (path != null) {
            web.loadUrl(base + path)
        } else if (web.url == null) {
            web.loadUrl("$base/")
        }
    }

    /** Up to when the server's list can be believed: not at all while reading done here has not reached it. */
    private fun knownAt(snapshot: ReadingSnapshot) = if (Store.get(this).pendingChapterIds().isEmpty()) snapshot.updatedAt else 0L

    /** A series page needs the server; offline, the saved chapters of that series open instead. */
    private fun openSavedSeries(url: String): Boolean {
        // Only when surely offline: a recent failed request is no reason to hijack a link the person tapped.
        if (!offline.knownUnreachable()) return false
        val uri = Uri.parse(url)
        if (uri.host != Uri.parse(prefs.serverUrl ?: return false).host) return false
        val id = Regex("^/series/(\\d+)/?$").matchEntire(uri.path ?: return false)?.groupValues?.get(1)?.toIntOrNull() ?: return false
        val saved = Store.get(this).all().filter { it.seriesId == id }
        if (saved.isEmpty()) return false
        val snapshot = ReadingSnapshot.load(this)
        val resume = SavedSeriesGroups.resumeChapter(saved, snapshot.items.firstOrNull { it.seriesId == id }?.chapterId, knownAt(snapshot))
        if (resume != null) {
            val target = "${prefs.serverUrl!!.trimEnd('/')}${Routes.reader(resume)}"
            // Drop the series page from history so Back does not bounce into the reader again.
            if (web.canGoBack()) web.goBack()
            web.post { web.loadUrl(target) }
            return true
        }
        startActivity(
            Intent(this, SeriesDownloadsActivity::class.java)
                .putExtra(SeriesDownloadsActivity.EXTRA_SERIES_ID, id)
                .putExtra(SeriesDownloadsActivity.EXTRA_TITLE, saved.first().seriesTitle),
        )
        if (web.canGoBack()) web.goBack()
        return true
    }

    fun toggleOfflineMode() {
        prefs.offlineMode = !prefs.offlineMode
        applyOfflineMode()
    }

    /** Offline mode changed: reload so the page asks again under the new rules. */
    private fun applyOfflineMode() {
        offlineModeSeen = prefs.offlineMode
        offline.forgetReachability()
        pageFailed = false
        offlineView.visibility = View.GONE
        web.reload()
    }

    fun serverOffline() = offline.knownUnreachable()

    /** True when the page asking is the configured server. */
    fun trusted(): Boolean {
        val server = Uri.parse(prefs.serverUrl ?: return false)
        val page = Uri.parse(currentUrl ?: return false)
        return page.host == server.host && page.port == server.port
    }

    private fun routeChanged(url: String) {
        val parsed = Uri.parse(url)
        val onServer = parsed.host == Uri.parse(prefs.serverUrl ?: return).host
        val now = onServer && Routes.isReader(parsed.path)
        runOnUiThread {
            reading = now
            loginShown = false
            webTurn = false
            applyChrome()
            updateSignInBar()
            scheduleLoginCheck()
        }
    }

    // ---- turning pages ----

    fun turn(direction: Turn) {
        runOnUiThread {
            web.evaluateJavascript(
                "window.dispatchEvent(new CustomEvent('maki-native-turn',{detail:'${direction.js}'}))", null,
            )
        }
    }

    /** True for a gamepad or any other attached device, never the phone's own keys. */
    private fun fromController(event: KeyEvent): Boolean {
        val device = event.device ?: return false
        if (device.isVirtual) return false
        fun has(source: Int) = device.sources and source == source
        return has(InputDevice.SOURCE_GAMEPAD) || has(InputDevice.SOURCE_JOYSTICK) ||
            (Build.VERSION.SDK_INT >= 29 && device.isExternal)
    }

    private fun runPad(action: PadAction) {
        when (action) {
            PadAction.NONE -> Unit
            PadAction.NEXT_PAGE -> turn(Turn.NEXT)
            PadAction.PREV_PAGE -> turn(Turn.PREVIOUS)
            PadAction.BRIGHTNESS_UP, PadAction.BRIGHTNESS_DOWN -> runOnUiThread {
                val attrs = window.attributes
                val now = if (attrs.screenBrightness < 0) 0.5f else attrs.screenBrightness
                attrs.screenBrightness = (now + if (action == PadAction.BRIGHTNESS_UP) 0.1f else -0.1f).coerceIn(0.02f, 1f)
                window.attributes = attrs
            }
            else -> runOnUiThread {
                web.evaluateJavascript(
                    "window.dispatchEvent(new CustomEvent('maki-native-action',{detail:'${action.js}'}))", null,
                )
            }
        }
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        if (reading && webTurn && prefs.controllerEnabled && fromController(event)) {
            val action = prefs.controllerMap[event.keyCode]
            if (action != null && action != PadAction.NONE) {
                if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0) runPad(action)
                return true
            }
        }
        if (reading && webTurn) {
            val direction = PageTurnMap.forKey(event.keyCode, prefs.turnConfig())
            if (direction != null) {
                if (event.action == KeyEvent.ACTION_DOWN && event.repeatCount == 0) turn(direction)
                return true
            }
        }
        return super.dispatchKeyEvent(event)
    }

    override fun dispatchTouchEvent(ev: MotionEvent): Boolean {
        if (reading && webTurn) {
            when (ev.actionMasked) {
                MotionEvent.ACTION_DOWN -> if (ev.getToolType(0) == MotionEvent.TOOL_TYPE_STYLUS) {
                    PageTurnMap.forStylus(ev.buttonState, prefs.turnConfig())?.let {
                        swallowStylus = true
                        turn(it)
                        return true
                    }
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> if (swallowStylus) {
                    swallowStylus = false
                    return true
                }
                else -> if (swallowStylus) return true
            }
        }
        return super.dispatchTouchEvent(ev)
    }

    override fun dispatchGenericMotionEvent(ev: MotionEvent): Boolean {
        if (reading && webTurn && ev.actionMasked == MotionEvent.ACTION_BUTTON_PRESS) {
            PageTurnMap.forStylus(ev.actionButton, prefs.turnConfig())?.let {
                turn(it)
                return true
            }
        }
        return super.dispatchGenericMotionEvent(ev)
    }

    // ---- device ----

    /** Tells the app when a pull would be a scroll or a drag, not a refresh. Installed once per page load. */
    private fun installPullGuard() {
        web.evaluateJavascript(
            "(function(){if(window.__makiPull)return;window.__makiPull=true;var top=true,blocked=false,last=null;" +
                "function send(){var v=top&&!blocked;if(v!==last){last=v;MakiNative.pull(v)}}" +
                "document.addEventListener('scroll',function(e){var t=e.target;" +
                "var y=(t===document||t===document.documentElement||t===document.body)?(window.scrollY||document.documentElement.scrollTop||0):t.scrollTop;" +
                "top=y<=0;send()},true);" +
                "document.addEventListener('touchstart',function(e){var t=e.target;" +
                "blocked=!!(t&&t.closest&&t.closest('[role=dialog],.reader-root,.tapzone-preview,input,textarea,[data-no-pull]'));send()},true)})()",
            null,
        )
    }

    /**
     * The mobile view's footer judges "up to date" by what it was built with, and an older server's web build
     * knows nothing of this app's needs. The app's verdict replaces that line, in an element of its own so
     * the page's rendering is left alone.
     */
    private fun showNoticeInFooter(message: String?) {
        val text = org.json.JSONObject.quote(message ?: "")
        web.evaluateJavascript(
            "(function(m){var s=document.getElementById('maki-vn-style'),n=document.getElementById('maki-vn');" +
                "if(!m){if(s)s.remove();if(n)n.remove();return}" +
                "if(!s){s=document.createElement('style');s.id='maki-vn-style';" +
                "s.textContent='.lite-status-row[data-state]{display:none}#maki-vn{color:var(--warn,#d9a13b)}';document.head.appendChild(s)}" +
                "var f=document.querySelector('.lite-status');if(!f)return;" +
                "if(!n){n=document.createElement('div');n.id='maki-vn';f.appendChild(n)}n.textContent=m})($text)",
            null,
        )
    }

    /** Paints the area behind the system bars in the page's own background, with icons that read on it. */
    private fun matchBarsToPage() {
        web.evaluateJavascript(
            "(function(){for(var e of [document.body,document.documentElement]){var c=getComputedStyle(e).backgroundColor;" +
                "if(c&&c!=='transparent'&&c!=='rgba(0, 0, 0, 0)')return c}return ''})()",
        ) { raw ->
            val parts = Regex("\\d+").findAll(raw ?: "").map { it.value.toInt() }.toList()
            val color = if (parts.size >= 3) Color.rgb(parts[0], parts[1], parts[2]) else getColor(R.color.surface_dark)
            root.setBackgroundColor(color)
            val light = ColorUtils.calculateLuminance(color) > 0.5
            val controller = WindowInsetsControllerCompat(window, window.decorView)
            controller.isAppearanceLightStatusBars = light
            controller.isAppearanceLightNavigationBars = light
        }
    }

    /** Brightness, rotation, bars, cutout and wake lock, all of which only apply while a chapter is open. */
    fun applyChrome() {
        val controller = WindowInsetsControllerCompat(window, window.decorView)
        val immersive = reading && prefs.immersive
        if (immersive) {
            controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            controller.hide(WindowInsetsCompat.Type.systemBars())
        } else {
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
        window.statusBarColor = Color.TRANSPARENT
        window.navigationBarColor = Color.TRANSPARENT
        if (Build.VERSION.SDK_INT >= 29) {
            window.isStatusBarContrastEnforced = false
            window.isNavigationBarContrastEnforced = false
        }
        matchBarsToPage()

        val attrs = window.attributes
        attrs.screenBrightness =
            if (reading && prefs.brightnessOverride) prefs.brightness / 100f
            else WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE
        if (Build.VERSION.SDK_INT >= 28) {
            attrs.layoutInDisplayCutoutMode =
                if (reading && prefs.cutout) WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
                else WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_DEFAULT
        }
        window.attributes = attrs

        if (reading && prefs.keepAwake) window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        else window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        requestedOrientation = prefs.orientation(if (reading) prefs.rotation else prefs.appRotation)
        remote?.setActive(reading && webTurn && prefs.remoteButtons)
        ViewCompat.requestApplyInsets(root)
    }

    fun layoutJson(): String {
        val width = resources.configuration.screenWidthDp
        val height = resources.configuration.screenHeightDp
        val dual = prefs.dualPage && Layouts.dual(width, height)
        return JSONObject().put("dual", dual).put("widthDp", width).put("heightDp", height).toString()
    }

    private fun pushLayout() {
        web.evaluateJavascript(
            "window.dispatchEvent(new CustomEvent('maki-native-layout',{detail:${layoutJson()}}))", null,
        )
    }

    fun openSettings() = startActivity(Intent(this, SettingsActivity::class.java))

    fun openDownloads() = startActivity(Intent(this, DownloadsActivity::class.java))

    fun openReaderTools() = ReaderTools.show(this, prefs) {
        applyChrome()
        pushLayout()
    }

    private fun askForNotifications() {
        if (Build.VERSION.SDK_INT < 33 || prefs.sp.getBoolean("asked_notifications", false)) return
        prefs.sp.edit().putBoolean("asked_notifications", true).apply()
        notifications.launch(android.Manifest.permission.POST_NOTIFICATIONS)
    }

    companion object {
        /** A cloud-off icon beside the header's own icons while the server is away; the reader has none to sit beside. */
        private const val OFFLINE_ICON = "(function(){if(window.__makiIcon)return;window.__makiIcon=1;" +
            "var svg='<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"19\" height=\"19\" viewBox=\"0 0 24 24\" fill=\"currentColor\">" +
            "<path d=\"M19.35,10.04C18.67,6.59 15.64,4 12,4c-1.48,0 -2.85,0.43 -4.01,1.17l1.46,1.46C10.21,6.23 11.08,6 12,6c3.04,0 5.5,2.46 5.5,5.5v0.5H19c1.66,0 3,1.34 3,3 0,1.13 -0.64,2.11 -1.56,2.62l1.45,1.45C23.16,18.16 24,16.68 24,15c0,-2.64 -2.05,-4.78 -4.65,-4.96zM3,5.27l2.75,2.74C2.56,8.15 0,10.77 0,14c0,3.31 2.69,6 6,6h11.73l2,2L21,20.73 4.27,4 3,5.27zM7.73,10l8,8H6c-2.21,0 -4,-1.79 -4,-4s1.79,-4 4,-4h1.73z\"/></svg>';" +
            "setInterval(function(){var el=document.getElementById('maki-offline-icon');" +
            "if(!(window.MakiNative&&MakiNative.offline())){if(el)el.remove();return}" +
            "if(el&&el.isConnected)return;" +
            "var first=[].slice.call(document.querySelectorAll('.mantine-ActionIcon-root')).filter(function(b){var r=b.getBoundingClientRect();return r.top>=0&&r.top<120&&r.width>0})[0];" +
            "if(!first)return;var c=first.cloneNode(false);c.id='maki-offline-icon';c.removeAttribute('onclick');" +
            "c.setAttribute('aria-label','Offline');c.onclick=function(){MakiNative.toggleOffline()};c.innerHTML=svg;first.parentNode.insertBefore(c,first)},1000)})()"

        /** Hides the web app's error toasts about the server being away: the offline bar already says so. */
        private const val QUIET_OFFLINE = "(function(){if(window.__makiQuiet)return;window.__makiQuiet=1;" +
            "var re=/API 50\\d|offline|failed to fetch|networkerror|load failed|network request failed/i;" +
            "new MutationObserver(function(){if(!(window.MakiNative&&MakiNative.offline()))return;" +
            "document.querySelectorAll('.mantine-Notification-root').forEach(function(n){" +
            "if(re.test(n.textContent))n.style.display='none'})})" +
            ".observe(document.documentElement,{childList:true,subtree:true,characterData:true})})()"

        const val ACTION_OPEN = "dev.fokuroru.reader.OPEN"
        const val ACTION_CONTINUE = "dev.fokuroru.reader.CONTINUE"
        const val ACTION_LATEST = "dev.fokuroru.reader.LATEST"
        const val EXTRA_PATH = "path"
        private const val TURN_PROBE = "window.__makiTurn === true"
        private const val LOGIN_PROBE =
            "!!document.querySelector('input[type=password]') && !document.querySelector('.app-navbar, .reader-root, .lite')"
        private const val TICK_MS = 60 * 1000L
        private const val PAGE_REFRESH_MS = 30 * 1000L
        private const val CONTINUE_WAIT_MS = 1_500L
        private const val SAVED_SYNC_MS = 5 * 60 * 1000L
        private const val SHELL_REFRESH_MS = 30 * 60 * 1000L
    }
}
