package app.lumio.cast.ui

import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.CompositionLocalProvider
import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.provider.Settings as AndroidSettings
import android.widget.Toast
import androidx.activity.compose.BackHandler
import androidx.activity.compose.PredictiveBackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.ContentTransform
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.layout.layoutId
import androidx.compose.animation.ExperimentalSharedTransitionApi
import androidx.compose.animation.SharedTransitionLayout
import androidx.compose.animation.SharedTransitionScope
import androidx.compose.animation.core.Animatable
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Cast
import androidx.compose.material.icons.rounded.Devices
import androidx.compose.material.icons.rounded.Folder
import androidx.compose.material.icons.rounded.Settings
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.SaveableStateHolder
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.platform.LocalLifecycleOwner
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.ContextCompat
import androidx.core.view.WindowCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import app.lumio.cast.LumioRuntime
import app.lumio.cast.service.CastService
import app.lumio.cast.service.CastState
import app.lumio.cast.service.NotificationHelper
import app.lumio.core.ViewerRole
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.collectLatest

/** The four top-level destinations of the Android app. */
enum class AppTab(val label: String, val route: String, val icon: ImageVector) {
    DEVICES("设备", "devices", Icons.Rounded.Devices),
    CAST("投屏", "cast", Icons.Rounded.Cast),
    FILES("文件", "files", Icons.Rounded.Folder),
    SETTINGS("设置", "settings", Icons.Rounded.Settings),
}

/** Android 14 and later would first offer a single app, which is not what anybody means here. */
private fun wholeScreen(manager: MediaProjectionManager): Intent =
    if (Build.VERSION.SDK_INT >= 34) manager.createScreenCaptureIntent(android.media.projection.MediaProjectionConfig.createConfigForDefaultDisplay())
    else manager.createScreenCaptureIntent()

/**
 * The application shell: theme, edge-to-edge chrome, four tabs and the device-to-session
 * shared-bounds transition. Service consent, capture and session networking live in the runtime.
 */
@OptIn(ExperimentalSharedTransitionApi::class)
@Composable
fun LumioRoot(runtime: LumioRuntime) {
    val settings by runtime.settings.values.collectAsState()
    val pairing by runtime.node.pairing.collectAsState()
    val casting by CastState.activeFlow.collectAsState()
    val viewer = runtime.viewer
    var tab by rememberSaveable { mutableStateOf(AppTab.DEVICES) }
    // Outside of the change between list and session, so that the list is where it was when the session is over.
    val pages = rememberSaveableStateHolder()
    var backProgress by remember { mutableFloatStateOf(0f) }
    var accessibilityEnabled by remember { mutableStateOf(false) }
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current

    // The accessibility switch lives in system settings; refresh when the user comes back.
    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) {
                accessibilityEnabled = try { runtime.accessibilityEnabled() } catch (_: Exception) { false }
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        accessibilityEnabled = try { runtime.accessibilityEnabled() } catch (_: Exception) { false }
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    // Requests coming from the share sheet, the document picker and the file notifications.
    LaunchedEffect(runtime) {
        runtime.requestedTab.collectLatest { route ->
            if (route != null) {
                AppTab.entries.firstOrNull { it.route == route }?.let { tab = it }
                runtime.requestedTab.value = null
            }
        }
    }

    val projectionManager = remember { context.getSystemService(MediaProjectionManager::class.java) }
    val projectionLauncher = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        val data = result.data
        if (result.resultCode == Activity.RESULT_OK && data != null) {
            try {
                CastService.start(context, result.resultCode, data)
            } catch (e: Exception) {
                runtime.node.declineCast()
                NotificationHelper.alert(context, "无法开始投屏", e.message ?: "请稍后再试")
            }
        } else runtime.node.declineCast()
    }
    val audioLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (!granted) {
            Toast.makeText(context, "未允许录音权限，本次只共享画面，不共享系统声音。", Toast.LENGTH_LONG).show()
        }
        // A declined audio permission still lets the user cast; the source keeps sendsAudio false.
        try { projectionManager?.let { projectionLauncher.launch(wholeScreen(it)) } } catch (_: Exception) {}
    }
    val notificationLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {
        // Even when notification permission is declined the user can cast; the system task
        // manager still shows the foreground capture. Consent itself is always requested fresh.
        val missingAudio = runtime.settings.values.value.castAudio &&
            ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED
        if (missingAudio) {
            // Playback capture is privacy-sensitive too: ask only right before casting and continue
            // with a video-only stream if the user declines.
            try { audioLauncher.launch(Manifest.permission.RECORD_AUDIO) } catch (_: Exception) {}
        } else {
            try { projectionManager?.let { projectionLauncher.launch(wholeScreen(it)) } } catch (_: Exception) {}
        }
    }
    val beginCapture: () -> Unit = {
        try {
            val needsNotification = Build.VERSION.SDK_INT >= 33 &&
                ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
            if (needsNotification && !casting) {
                notificationLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
            } else if (!casting && settings.castAudio &&
                ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                audioLauncher.launch(Manifest.permission.RECORD_AUDIO)
            } else if (projectionManager != null && !casting) {
                projectionLauncher.launch(wholeScreen(projectionManager))
            }
        } catch (e: Exception) {
            NotificationHelper.alert(context, "无法开始投屏", e.message ?: "系统没有提供屏幕录制服务")
        }
    }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
        if (uris.isNotEmpty()) runtime.offerSendUris(uris)
    }

    fun openAccessibilitySettings() {
        try {
            context.startActivity(Intent(AndroidSettings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } catch (e: Exception) {
            NotificationHelper.alert(context, "无法打开系统设置", e.message ?: "请手动打开 设置 › 无障碍")
        }
    }

    // An incoming "watch my screen" request from a trusted peer asks for fresh MediaProjection consent.
    val pendingCaster = runtime.pendingCastRequest.collectAsState().value

    LumioTheme(choice = settings.theme, reduceMotion = settings.reduceMotion, haptics = settings.haptics) {
        val colors = LocalLumioColors.current
        val motion = LocalLumioMotion.current
        val view = LocalView.current
        SideEffect {
            (view.context as? Activity)?.window?.let { window ->
                WindowCompat.getInsetsController(window, view).apply {
                    isAppearanceLightStatusBars = !colors.dark
                    isAppearanceLightNavigationBars = !colors.dark
                }
            }
        }

        pairing?.let { request -> IncomingPairingDialog(request) { request.answer(it) } }

        if (pendingCaster != null) {
            AlertDialog(
                onDismissRequest = { runtime.pendingCastRequest.value = null; runtime.node.declineCast() },
                containerColor = colors.surface,
                titleContentColor = colors.ink,
                textContentColor = colors.inkSoft,
                title = { Text("有人想观看你的屏幕", style = MaterialTheme.typography.headlineMedium) },
                text = {
                    Text(
                        "${pendingCaster} 想观看这台设备的屏幕。\n\n每次开始共享前，系统都会再次询问你是否允许录制或投放屏幕；只有你允许后才会开始。",
                        style = MaterialTheme.typography.bodyLarge,
                    )
                },
                confirmButton = {
                    TextButton(onClick = { runtime.pendingCastRequest.value = null; if (!casting) beginCapture() }) {
                        Text("继续", color = colors.teal, style = MaterialTheme.typography.titleMedium)
                    }
                },
                dismissButton = {
                    TextButton(onClick = { runtime.pendingCastRequest.value = null; runtime.node.declineCast() }) {
                        Text("拒绝", color = colors.inkSoft, style = MaterialTheme.typography.titleMedium)
                    }
                },
            )
        }

        Box(Modifier.fillMaxSize().background(colors.bg)) {
            SharedTransitionLayout(Modifier.fillMaxSize()) {
                val sharedScope = this
                AnimatedContent(
                    targetState = viewer,
                    // Both fill the window, so there is no size to animate.
                    transitionSpec = { ContentTransform(motion.appear(), motion.vanish(), sizeTransform = null) },
                    label = "device-to-session",
                ) { controller ->
                    val animatedScope = this
                    // The screen of a device in the list and the session in it are the same object. Without motion one just fades into the other.
                    val shared: @Composable (String) -> Modifier = { fingerprint ->
                        if (motion.reduceMotion) Modifier else with(sharedScope) {
                            Modifier.sharedBounds(
                                rememberSharedContentState("device-$fingerprint"),
                                animatedScope,
                                enter = motion.appear(motion.boundsMs),
                                exit = motion.vanish(motion.boundsMs),
                                boundsTransform = { _, _ -> motion.morph() },
                                resizeMode = SharedTransitionScope.ResizeMode.ScaleToBounds(ContentScale.Crop),
                                clipInOverlayDuringTransition = OverlayClip(ScreenShape),
                            )
                        }
                    }
                    if (controller != null) {
                        // The list below is only a picture from the first frame on: what the growing screen does not cover yet takes no touch either.
                        Box(Modifier.fillMaxSize().pointerInput(Unit) {}) {
                            SessionScreen(
                                controller = controller,
                                // On its way home it must not end the session that was begun after it.
                                onExit = { if (runtime.viewer === controller) runtime.endViewer() },
                                modifier = shared(controller.device.fingerprint).fillMaxSize(),
                                inPip = runtime.inPip,
                                leaving = runtime.viewer !== controller,
                            )
                        }
                    } else {
                        Column(Modifier.fillMaxSize()) {
                            Box(Modifier.weight(1f).fillMaxWidth().statusBarsPadding()) {
                                PageStack(tab, pages, { backProgress }) { page, shown -> when (page) {
                                    AppTab.DEVICES -> DevicesScreen(
                                        devices = runtime.node.devices.whileShown(shown),
                                        localDeviceId = runtime.node.identity.deviceId,
                                        discovering = runtime.node.discovering,
                                        onRefresh = { try { runtime.node.refresh() } catch (_: Exception) {} },
                                        onConnect = { if (it.online) runtime.connect(it) else runtime.wakeAndConnect(it) },
                                        canWake = runtime::canWake,
                                        waking = runtime.waking.whileShown(shown),
                                        onWatch = { runtime.connect(it, ViewerRole.WATCH) },
                                        onForget = runtime::forget,
                                        modifier = Modifier.fillMaxSize(),
                                        // On a page that is not in front there is no screen that a session could grow out of.
                                        sharedModifier = { if (shown) shared(it.fingerprint) else Modifier },
                                    )
                                    AppTab.CAST -> CastScreen(
                                        host = runtime.node.host.whileShown(shown),
                                        casting = casting,
                                        settings = settings,
                                        accessibilityEnabled = accessibilityEnabled,
                                        deviceName = settings.deviceName.ifBlank { "我的 Android 手机" },
                                        onStart = beginCapture,
                                        onStop = { CastService.stop(context) },
                                        onToggleControl = { on -> runtime.settings.update { it.copy(allowControl = on) } },
                                        onOpenAccessibility = ::openAccessibilitySettings,
                                        modifier = Modifier.fillMaxSize(),
                                        onOpenSettings = { tab = AppTab.SETTINGS },
                                        fullControl = app.lumio.cast.shell.ShellControl.available.whileShown(shown),
                                    )
                                    AppTab.FILES -> FilesScreen(
                                        transfers = runtime.node.transfers.whileShown(shown),
                                        pendingFiles = runtime.pendingSendFiles.whileShown(shown),
                                        devices = runtime.node.devices.whileShown(shown),
                                        notice = runtime.fileNotice.whileShown(shown),
                                        allowFiles = settings.allowFiles,
                                        onPickFiles = { try { picker.launch(arrayOf("*/*")) } catch (e: Exception) { runtime.fileNotice.value = e.message ?: "无法打开文件选择器" } },
                                        onSendTo = { device -> runtime.sendQueued(device) },
                                        onCancelPending = { runtime.cancelQueued() },
                                        onCancelTransfer = { key -> try { runtime.node.cancelTransfer(key) } catch (_: Exception) {} },
                                        onClearTransfers = { try { runtime.node.clearTransfers() } catch (_: Exception) {} },
                                        onDismissNotice = { runtime.fileNotice.value = null },
                                        modifier = Modifier.fillMaxSize(),
                                    )
                                    AppTab.SETTINGS -> SettingsScreen(
                                        settings = settings,
                                        accessibilityEnabled = accessibilityEnabled,
                                        onChange = { next -> runtime.settings.update { next } },
                                        onOpenAccessibility = ::openAccessibilitySettings,
                                        modifier = Modifier.fillMaxSize(),
                                        update = runtime.updater.state.whileShown(shown),
                                        onUpdate = runtime.updater::next,
                                    )
                                } }
                            }
                            LumioBottomBar(current = tab, onSelect = { tab = it })
                        }
                    }
                }
            }
        }

        // Predictive back for tabs: the device page is the root and shows through the page in front
        // during the gesture; only a completed one commits. Sessions handle back separately.
        if (viewer == null) {
            PredictiveBackHandler(enabled = tab != AppTab.DEVICES) { events ->
                var completed = false
                try {
                    events.collect { event -> backProgress = event.progress }
                    completed = true
                } finally {
                    backProgress = 0f
                    if (completed) tab = AppTab.DEVICES
                }
            }
        } else {
            BackHandler(enabled = viewer != null) {
                val c = runtime.viewer
                if (c != null) {
                    when {
                        c.layoutPanelOpen -> { c.layoutPanelOpen = false; c.editingPadId = null; c.editingKeyId = null }
                        c.padEditing -> { c.padEditing = false; c.editingPadId = null }
                        c.keysEditing -> { c.keysEditing = false; c.editingKeyId = null }
                        c.qualityOpen -> c.qualityOpen = false
                        c.keyboardOpen -> c.keyboardOpen = false
                        c.sheetOpen -> c.sheetOpen = false
                        c.mouseCaptured -> c.releaseMouseCapture()
                        else -> runtime.endViewer()
                    }
                }
            }
        }
    }
}

/** What a page shows. One that nobody sees keeps its last values, so what changes ten times a second costs nothing there. */
@Composable
private fun <T> StateFlow<T>.whileShown(shown: Boolean): T {
    val last = remember(this, shown) { mutableStateOf(value) }
    LaunchedEffect(last) { if (shown) collect { last.value = it } }
    return last.value
}

/** False on a page that stays composed while another one is shown. Its dialogs are windows of their own and would lie over the other page. */
internal val LocalPageInFront = compositionLocalOf { true }

/**
 * The pages lie on top of each other. A visited one stays composed but is neither measured nor placed, so the next visit costs nothing and finds
 * everything as it was. The old page is gone in the frame of the touch; the new one is there in the same frame and clears up within a few more.
 * Two pages that shine through each other would only be restless.
 * [back] is how far the system gesture has pulled the page in front away from the device page, 0 to 1.
 */
@Composable
internal fun PageStack(current: AppTab, saved: SaveableStateHolder, back: () -> Float = { 0f }, page: @Composable (AppTab, shown: Boolean) -> Unit) {
    val motion = LocalLumioMotion.current
    val paper = LocalLumioColors.current.bg
    // In the order of the visits; the last one is in front and the one before it lies below.
    val visited = remember { ArrayList<AppTab>() }
    val turn = remember(current) {
        val first = visited.isEmpty()
        visited.remove(current)
        visited.add(current)
        Animatable(if (first) 1f else 0f)
    }
    val focus = LocalFocusManager.current
    val focused = remember { booleanArrayOf(false) }
    LaunchedEffect(turn) {
        // A field on the page that went would keep the keyboard open.
        if (focused[0]) focus.clearFocus()
        turn.animateTo(1f, motion.fade(motion.inMs))
    }
    val pulled by remember { derivedStateOf { back() > 0f } }
    if (pulled && AppTab.DEVICES !in visited) visited.add(0, AppTab.DEVICES)
    Layout(modifier = Modifier.onFocusChanged { focused[0] = it.hasFocus }, content = {
        for (tab in AppTab.entries) if (tab in visited) key(tab) {
            saved.SaveableStateProvider(tab) {
                // Opaque for the eye and for the finger: the handler in front is empty and keeps touches from the page below. A finger that already
                // lay on a page when it went would still press what is under it, so a page that is away takes everything for itself.
                val front = tab == current
                Box(Modifier.layoutId(tab).fillMaxSize().background(paper).pointerInput(front) {
                    if (!front) awaitPointerEventScope { while (true) awaitPointerEvent(PointerEventPass.Initial).changes.forEach { it.consume() } }
                }) { CompositionLocalProvider(LocalPageInFront provides front) { page(tab, front || pulled && tab == AppTab.DEVICES) } }
            }
        }
    }) { measurables, constraints ->
        fun lay(tab: AppTab?) = measurables.firstOrNull { it.layoutId == tab }?.measure(constraints)
        val below = if (pulled) lay(AppTab.DEVICES.takeIf { it != current }) else null
        val front = lay(current)
        layout(constraints.maxWidth, constraints.maxHeight) {
            below?.place(0, 0)
            front?.placeWithLayer(0, 0, zIndex = 1f) {
                alpha = if (pulled) 1f - motion.pageFrom * back() else motion.pageFrom + (1f - motion.pageFrom) * turn.value
                translationY = if (motion.reduceMotion) 0f else motion.pageTravel.toPx() * (1f - turn.value)
            }
        }
    }
}

@Composable
internal fun LumioBottomBar(current: AppTab, onSelect: (AppTab) -> Unit) {
    val colors = LocalLumioColors.current
    Surface(color = colors.surface, tonalElevation = 0.dp, shadowElevation = 0.dp) {
        Column(Modifier.fillMaxWidth()) {
            Box(Modifier.fillMaxWidth().height(1.dp).background(colors.line))
            Row(
                Modifier.fillMaxWidth().navigationBarsPadding().height(64.dp).padding(horizontal = 8.dp).selectableGroup(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.SpaceEvenly,
            ) {
                AppTab.entries.forEach { item ->
                    val selected = item == current
                    Column(
                        Modifier.weight(1f).fillMaxSize().clip(RoundedCornerShape(10.dp)).selectable(
                            selected = selected,
                            role = Role.Tab,
                            onClick = { onSelect(item) },
                        ).padding(top = 8.dp),
                        horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.Center,
                    ) {
                        Box(
                            Modifier.clip(RoundedCornerShape(8.dp)).background(if (selected) colors.tealWash else Color.Transparent).padding(horizontal = 18.dp, vertical = 4.dp),
                            contentAlignment = Alignment.Center,
                        ) {
                            Icon(item.icon, contentDescription = item.label, tint = if (selected) colors.teal else colors.inkSoft, modifier = Modifier.size(22.dp))
                        }
                        Spacer(Modifier.height(2.dp))
                        Text(
                            item.label,
                            style = MaterialTheme.typography.bodySmall.copy(
                                color = if (selected) colors.teal else colors.inkSoft,
                                fontSize = 11.sp,
                                fontWeight = if (selected) androidx.compose.ui.text.font.FontWeight.SemiBold else androidx.compose.ui.text.font.FontWeight.Normal,
                            ),
                        )
                    }
                }
            }
        }
    }
}
