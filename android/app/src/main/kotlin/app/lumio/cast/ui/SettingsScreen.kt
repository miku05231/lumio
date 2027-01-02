package app.lumio.cast.ui

import androidx.compose.runtime.LaunchedEffect
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import app.lumio.cast.UpdateState
import app.lumio.cast.AppSettings
import app.lumio.cast.ThemeChoice
import app.lumio.core.PROTOCOL_VERSION
import app.lumio.core.VideoCodec

@Composable
private fun <T> ChoiceDialog(open: Boolean, title: String, options: List<Pair<T, String>>, selected: T, onSelect: (T) -> Unit, onDismiss: () -> Unit) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    LumioDialog(open, onDismiss) {
        FloatingSurface(Modifier.widthIn(max = 360.dp).fillMaxWidth(), shape = RoundedCornerShape(14.dp)) {
            Column(Modifier.padding(top = 20.dp, bottom = 12.dp)) {
                Text(title, style = typo.headlineMedium.copy(color = colors.ink), modifier = Modifier.padding(horizontal = 22.dp))
                Spacer(Modifier.height(8.dp))
                Column(Modifier.heightIn(max = 440.dp).verticalScroll(rememberScrollState())) {
                    options.forEach { (value, label) ->
                        val checked = value == selected
                        Row(
                            Modifier.fillMaxWidth().pressable(RectangleShape) { onSelect(value) }.padding(horizontal = 22.dp, vertical = 14.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(label, style = typo.bodyLarge.copy(color = if (checked) colors.teal else colors.ink, fontWeight = if (checked) FontWeight.SemiBold else FontWeight.Normal), modifier = Modifier.weight(1f))
                            if (checked) Icon(Icons.Rounded.Check, "已选择", tint = colors.teal, modifier = Modifier.size(20.dp))
                        }
                    }
                }
                Spacer(Modifier.height(4.dp))
                LumioButton("关闭", onDismiss, Modifier.fillMaxWidth().padding(horizontal = 22.dp), primary = false, compact = true)
            }
        }
    }
}

@Composable
private fun <T> ChoiceSettingRow(title: String, subtitle: String?, value: T, options: List<Pair<T, String>>, onSelect: (T) -> Unit) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    var open by remember { mutableStateOf(false) }
    val label = options.firstOrNull { it.first == value }?.second ?: ""
    val front = LocalPageInFront.current
    LaunchedEffect(front) { if (!front) open = false }
    ChoiceDialog(open && front, title, options, value, onSelect = { open = false; onSelect(it) }, onDismiss = { open = false })
    Row(
        Modifier.fillMaxWidth().pressable(RoundedCornerShape(8.dp)) { open = true }.padding(vertical = 11.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(Modifier.weight(1f)) {
            Text(title, style = typo.bodyLarge.copy(color = colors.ink, fontWeight = FontWeight.Medium))
            if (subtitle != null) Text(subtitle, style = typo.bodySmall.copy(color = colors.inkSoft, lineHeight = 18.sp))
        }
        Spacer(Modifier.width(10.dp))
        Text(label, style = typo.bodyMedium.copy(color = colors.teal, fontWeight = FontWeight.Medium), maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.widthIn(max = 150.dp))
        Icon(Icons.Rounded.KeyboardArrowDown, null, tint = colors.inkSoft, modifier = Modifier.size(18.dp))
    }
}

@Composable
private fun ThemeSegmented(current: ThemeChoice, onSelect: (ThemeChoice) -> Unit) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    val choices = listOf(ThemeChoice.SYSTEM to "跟随系统", ThemeChoice.LIGHT to "浅色", ThemeChoice.DARK to "深色")
    Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).background(colors.surfaceHigh).padding(3.dp), horizontalArrangement = Arrangement.spacedBy(3.dp)) {
        choices.forEach { (choice, label) ->
            val selected = choice == current
            Surface(
                onClick = { onSelect(choice) }, modifier = Modifier.weight(1f), shape = RoundedCornerShape(6.dp),
                color = if (selected) colors.tealWash else Color.Transparent,
                border = if (selected) BorderStroke(1.dp, colors.teal.copy(alpha = 0.4f)) else null,
                tonalElevation = 0.dp, shadowElevation = 0.dp,
            ) {
                Box(Modifier.padding(vertical = 9.dp, horizontal = 4.dp), contentAlignment = Alignment.Center) {
                    Text(label, style = typo.bodyMedium.copy(color = if (selected) colors.teal else colors.inkSoft, fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal), maxLines = 1, textAlign = androidx.compose.ui.text.style.TextAlign.Center)
                }
            }
        }
    }
}

@Composable
private fun CardDivider() {
    HorizontalDivider(color = LocalLumioColors.current.line, thickness = 1.dp)
}

/**
 * 设置: appearance, viewing defaults, privacy and this-device identity. Every row is a real preference read
 * by AppSettings/SettingsStore; nothing here is a mock toggle.
 */
@Composable
fun SettingsScreen(
    settings: AppSettings,
    accessibilityEnabled: Boolean = false,
    onChange: (AppSettings) -> Unit = {},
    onOpenAccessibility: () -> Unit = {},
    modifier: Modifier = Modifier,
    update: UpdateState = UpdateState.Idle,
    onUpdate: () -> Unit = {},
    contentPadding: PaddingValues = PaddingValues(horizontal = 20.dp, vertical = 8.dp),
) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    var name by remember(settings.deviceName) { mutableStateOf(settings.deviceName) }
    val fpsOptions = listOf(30 to "30 fps", 60 to "60 fps", 90 to "90 fps", 120 to "120 fps")
    val bitrateOptions = listOf(0 to "自动", 4000 to "4 Mbps", 8000 to "8 Mbps", 12000 to "12 Mbps", 20000 to "20 Mbps", 30000 to "30 Mbps")
    val resolutionOptions = listOf(-1 to "跟随对方屏幕", 0 to "跟随本机屏幕", 720 to "720p", 1080 to "1080p", 1440 to "1440p", 2160 to "2160p")
    val codecOptions = listOf<Pair<VideoCodec?, String>>(null to "自动选择", VideoCodec.H264 to "H.264 · 兼容性最好", VideoCodec.HEVC to "H.265 / HEVC · 更省流量", VideoCodec.AV1 to "AV1 · 最新设备")
    val pointerOptions = listOf(0.6f to "慢", 0.8f to "稍慢", 1f to "标准", 1.3f to "稍快", 1.6f to "快")
    val castFpsOptions = listOf(0 to "跟随观看端", 30 to "30 fps", 60 to "60 fps", 90 to "90 fps", 120 to "120 fps")
    val castSizeOptions = listOf(0 to "跟随观看端", 720 to "720p · 省流量", 1080 to "1080p", 1440 to "1440p")

    BoxWithConstraints(modifier.fillMaxSize()) {
        val wide = maxWidth >= 720.dp
        val left: @Composable () -> Unit = {
            Column {
                SectionTitle("这台设备")
                LumioCard(padding = 18.dp) {
                    Text("设备名称", style = typo.bodyMedium.copy(color = colors.inkSoft, fontWeight = FontWeight.SemiBold))
                    Spacer(Modifier.height(8.dp))
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        OutlinedTextField(
                            value = name, onValueChange = { if (it.length <= 28) name = it }, modifier = Modifier.weight(1f), singleLine = true,
                            placeholder = { Text("例如：我的手机", style = typo.bodyLarge.copy(color = colors.inkFaint)) },
                            shape = RoundedCornerShape(8.dp),
                            colors = OutlinedTextFieldDefaults.colors(
                                focusedBorderColor = colors.teal, unfocusedBorderColor = colors.line,
                                focusedContainerColor = colors.surfaceHigh, unfocusedContainerColor = colors.surfaceHigh,
                                cursorColor = colors.teal, focusedTextColor = colors.ink, unfocusedTextColor = colors.ink,
                            ),
                        )
                        LumioButton("保存", { onChange(settings.copy(deviceName = name.trim())) }, compact = true, enabled = name.trim().isNotEmpty() && name.trim() != settings.deviceName)
                    }
                    Spacer(Modifier.height(6.dp))
                    Text("附近设备用这个名字认出你。最多 28 个字。", style = typo.bodySmall.copy(color = colors.inkFaint))
                }
                Spacer(Modifier.height(18.dp))
                SectionTitle("外观与手感")
                LumioCard(padding = 18.dp) {
                    Text("主题", style = typo.bodyLarge.copy(color = colors.ink, fontWeight = FontWeight.Medium))
                    Spacer(Modifier.height(9.dp))
                    ThemeSegmented(settings.theme) { onChange(settings.copy(theme = it)) }
                    Spacer(Modifier.height(8.dp))
                    CardDivider()
                    SettingSwitchRow(
                        title = "减少动态效果",
                        description = "关闭位移、缩放和滚动数字，只留下很短的淡入淡出。",
                        checked = settings.reduceMotion, onChange = { onChange(settings.copy(reduceMotion = it)) },
                    )
                    CardDivider()
                    SettingSwitchRow(
                        title = "触感反馈",
                        description = "按下按键、虚拟手柄和连接成功时轻轻振动。",
                        checked = settings.haptics, onChange = { onChange(settings.copy(haptics = it)) },
                    )
                }
            }
        }
        val right: @Composable () -> Unit = {
            Column {
                SectionTitle("观看体验")
                LumioCard(padding = 18.dp) {
                ChoiceSettingRow("画质分辨率", "跟随本机时按这块屏幕的长边请求；从不放大低分辨率屏幕。", settings.resolution, resolutionOptions) { v -> onChange(settings.copy(resolution = v)) }
                    CardDivider()
                    ChoiceSettingRow("目标帧率", "不会超过对方屏幕的实际刷新率。", settings.fps, fpsOptions) { v -> onChange(settings.copy(fps = v)) }
                    CardDivider()
                    ChoiceSettingRow("码率上限", "自动会根据画面和帧率调节；也可以手动限定上限。", settings.bitrateKbps, bitrateOptions) { v -> onChange(settings.copy(bitrateKbps = v)) }
                    CardDivider()
                    ChoiceSettingRow("视频编码", "优先使用你选择的编码；对方不支持时会自动换用可解码的格式。", settings.codec, codecOptions) { v -> onChange(settings.copy(codec = v)) }
                    CardDivider()
                    SettingSwitchRow(
                        title = "画面铺满屏幕",
                        description = "裁切少量边缘去掉黑边，随时可以在会话里切回完整画面。",
                        checked = settings.fill, onChange = { onChange(settings.copy(fill = it)) },
                    )
                    CardDivider()
                    SettingSwitchRow(
                        title = "平滑解码",
                        description = "多缓冲一点，换取更稳的画面；动作类游戏可以关闭。",
                        checked = settings.smooth, onChange = { onChange(settings.copy(smooth = it)) },
                    )
                    CardDivider()
                    SettingSwitchRow(
                        title = "显示实时数据",
                        description = "在画面角落显示帧率、延迟和码率。",
                        checked = settings.showStats, onChange = { onChange(settings.copy(showStats = it)) },
                    )
                    CardDivider()
                    SettingSwitchRow(
                        title = "播放电脑声音",
                        description = "通过低延迟音频播放观看到的电脑声音。",
                        checked = settings.playAudio, onChange = { onChange(settings.copy(playAudio = it)) },
                    )
                    CardDivider()
                    SettingSwitchRow(
                        title = "画中画",
                        description = "回到桌面时，让小窗继续显示画面。",
                        checked = settings.pictureInPicture, onChange = { onChange(settings.copy(pictureInPicture = it)) },
                    )
                    CardDivider()
                    SettingSwitchRow(
                        title = "连接时唤醒对方",
                        description = "对方在睡眠时，用局域网唤醒请求叫醒它。",
                        checked = settings.wakeOnConnect, onChange = { onChange(settings.copy(wakeOnConnect = it)) },
                    )
                    CardDivider()
                    ChoiceSettingRow("指针速度", "鼠标、触控板移动的灵敏度。", settings.pointerSpeed, pointerOptions) { v -> onChange(settings.copy(pointerSpeed = v)) }
                    CardDivider()
                    SettingSwitchRow(
                        title = "触控板自然滚动",
                        description = "两指推内容，就像你在纸上推动它。",
                        checked = settings.naturalScroll, onChange = { onChange(settings.copy(naturalScroll = it)) },
                    )
                }
                Spacer(Modifier.height(18.dp))
                SectionTitle("控制与隐私")
                LumioCard(padding = 18.dp) {
                    SettingSwitchRow(
                        title = "允许观看者控制这台手机",
                        description = "关闭后别人只能看。开启后，配对设备可点按、滑动和输入文字。",
                        checked = settings.allowControl, onChange = { onChange(settings.copy(allowControl = it)) },
                    )
                    if (settings.allowControl) {
                        Spacer(Modifier.height(4.dp))
                        Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).background(if (accessibilityEnabled) colors.tealWash else colors.surfaceHigh).padding(12.dp), verticalAlignment = Alignment.CenterVertically) {
                            Icon(if (accessibilityEnabled) Icons.Rounded.CheckCircle else Icons.Rounded.Info, null, tint = if (accessibilityEnabled) colors.teal else colors.amber, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(8.dp))
                            Column(Modifier.weight(1f)) {
                                Text(if (accessibilityEnabled) "系统“远程控制”服务已开启" else "还需要开启系统“远程控制”服务", style = typo.bodyMedium.copy(color = colors.ink, fontWeight = FontWeight.Medium))
                                if (!accessibilityEnabled) Text("只有你亲自在系统设置里打开才生效。", style = typo.bodySmall.copy(color = colors.inkSoft))
                            }
                        }
                        if (!accessibilityEnabled) {
                            Spacer(Modifier.height(8.dp))
                            LumioButton("去开启系统服务", onOpenAccessibility, Modifier.fillMaxWidth(), primary = false, compact = true, icon = Icons.Rounded.AccessibilityNew)
                        }
                    }
                    CardDivider()
                    SettingSwitchRow(
                        title = "共享剪贴板",
                        description = "连接中可互相复制文字；只有你主动复制时才发送。",
                        checked = settings.allowClipboard, onChange = { onChange(settings.copy(allowClipboard = it)) },
                    )
                    CardDivider()
                    SettingSwitchRow(
                        title = "接收文件",
                        description = "允许已配对设备把文件发到“下载/Lumio”，关闭后 Enter 也会被拒绝。".replace("Enter", "文件"),
                        checked = settings.allowFiles, onChange = { onChange(settings.copy(allowFiles = it)) },
                    )
                    CardDivider()
                    SettingSwitchRow(
                        title = "共享系统声音",
                        description = "投屏时把媒体播放的声音一起传给观看者。下次投屏生效。",
                        checked = settings.castAudio, onChange = { onChange(settings.copy(castAudio = it)) },
                    )
                    CardDivider()
                    ChoiceSettingRow("投屏帧率上限", "观看端要求更高时，也不会超过这个数。下次投屏生效。", settings.castFps, castFpsOptions) { v -> onChange(settings.copy(castFps = v)) }
                    CardDivider()
                    ChoiceSettingRow("投屏画质上限", "按屏幕短边计算，不会放大画面。下次投屏生效。", settings.castSize, castSizeOptions) { v -> onChange(settings.copy(castSize = v)) }
                }
                Spacer(Modifier.height(18.dp))
                SectionTitle("关于")
                LumioCard(padding = 20.dp) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        BrandMark(size = 46.dp)
                        Spacer(Modifier.width(14.dp))
                        Column(Modifier.weight(1f)) {
                            Text("流光 Lumio", style = typo.titleLarge.copy(color = colors.ink))
                            Text("把屏幕，递到对方面前。", style = typo.bodyMedium.copy(color = colors.inkSoft))
                        }
                    }
                    Spacer(Modifier.height(14.dp))
                    CardDivider()
                    Spacer(Modifier.height(10.dp))
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text("版本 ${app.lumio.core.APP_VERSION}", style = typo.bodyMedium.copy(color = colors.ink, fontWeight = FontWeight.Medium))
                            Text("协议 v$PROTOCOL_VERSION · 仅局域网直连", style = typo.bodySmall.copy(color = colors.inkSoft))
                        }
                        PillTag("无账号 · 无云端")
                    }
                    Spacer(Modifier.height(12.dp))
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        Text(
                            when (update) {
                                UpdateState.Idle -> "点一下才会联网检查 GitHub 上的新版本"
                                UpdateState.Checking -> "正在检查最新版本"
                                UpdateState.Current -> "已经是最新版本"
                                is UpdateState.Available -> "有新版本 ${update.release.version}，${"%.1f".format(update.release.size / 1e6)} MB"
                                is UpdateState.Downloading -> "正在下载 ${update.release.version}，${(update.part * 100).toInt()}%"
                                is UpdateState.Ready -> "${update.release.version} 已下载。安装时投屏和连接会断开；如果系统要求，请先允许流光安装应用"
                                is UpdateState.Failed -> update.message
                            },
                            style = typo.bodySmall.copy(color = if (update is UpdateState.Failed) colors.amber else colors.inkSoft), modifier = Modifier.weight(1f),
                        )
                        Spacer(Modifier.width(10.dp))
                        LumioButton(
                            when (update) { is UpdateState.Available, is UpdateState.Downloading -> "下载"; is UpdateState.Ready -> "安装"; else -> "检查更新" },
                            onUpdate, primary = update is UpdateState.Available || update is UpdateState.Ready, compact = true,
                            enabled = update !is UpdateState.Checking && update !is UpdateState.Downloading,
                        )
                    }
                    Spacer(Modifier.height(10.dp))
                    Text("没有中央服务器，没有注册和登录。身份和信任关系只保存在这台设备上；配对过的电脑再次连接时仍会校验证书指纹。卸载应用会清除本机身份，需要重新配对。", style = typo.bodySmall.copy(color = colors.inkFaint, lineHeight = 18.sp))
                }
                Spacer(Modifier.height(12.dp))
            }
        }
        Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(contentPadding)) {
            PageHeader(title = "设置")
            if (wide) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(20.dp)) {
                    Column(Modifier.weight(1f)) { left() }
                    Column(Modifier.weight(1f)) { right() }
                }
            } else {
                left()
                Spacer(Modifier.height(18.dp))
                right()
            }
            Spacer(Modifier.height(10.dp))
        }
    }
}
