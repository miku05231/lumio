package app.lumio.cast.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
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
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import app.lumio.cast.AppSettings
import app.lumio.cast.ui.RollingNumber
import app.lumio.core.HostPhase
import app.lumio.core.HostStatus

/**
 * 投屏: this phone as the lit source. One large primary action requests a fresh system consent;
 * connected viewers and the optional remote-control permission sit underneath.
 */
@Composable
fun CastScreen(
    host: HostStatus,
    casting: Boolean,
    settings: AppSettings,
    accessibilityEnabled: Boolean,
    deviceName: String,
    onStart: () -> Unit,
    onStop: () -> Unit,
    onToggleControl: (Boolean) -> Unit,
    onOpenAccessibility: () -> Unit,
    modifier: Modifier = Modifier,
    contentPadding: PaddingValues = PaddingValues(horizontal = 20.dp, vertical = 8.dp),
    onOpenSettings: (() -> Unit)? = null,
    fullControl: Boolean = false,
) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    val viewers = host.viewers
    // Wide screens pair the hero with its live status instead of stretching a phone layout.
    // Short landscape windows shrink only the illustration so the primary action stays above the fold.
    BoxWithConstraints(modifier.fillMaxSize()) {
        val wide = maxWidth >= 720.dp
        val short = maxHeight < 520.dp
        // At large system font scales the caption needs the lower-left corner to itself.
        // Move the illustration up and to the right instead of letting the name run under it.
        val largeText = LocalDensity.current.fontScale > 1.2f
        val listModifier = Modifier.align(Alignment.TopCenter).widthIn(max = 1120.dp).fillMaxSize()
            .verticalScroll(rememberScrollState()).padding(contentPadding)

        val hero: @Composable () -> Unit = {
            LumioCard(padding = 0.dp, shape = RoundedCornerShape(14.dp)) {
                Column {
                    Box(Modifier.fillMaxWidth().height(if (short) 148.dp else 252.dp).background(Color(0xFF0B1718))) {
                        val artScale = if (short) 0.76f else if (largeText) 0.80f else 1f
                        // A long name needs the room beside the phone as well.
                        val aside = !wide && deviceName.sumOf { c -> if (c.code < 0x2E80) 1L else 2L } > 11
                        LitPhone(
                            casting,
                            Modifier.align(if (largeText) Alignment.TopEnd else if (aside) Alignment.CenterEnd else Alignment.Center)
                                .padding(end = if (largeText) 18.dp else if (aside) 22.dp else 0.dp, top = if (largeText) 22.dp else 0.dp)
                                .graphicsLayer { scaleX = artScale; scaleY = artScale },
                        )
                        Row(
                            Modifier.align(Alignment.TopStart).padding(14.dp).clip(RoundedCornerShape(50)).background(Color(0xCC122526)).padding(horizontal = 10.dp, vertical = 5.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            StatusDot(if (casting) colors.coral else Color(0xFF39C5BB), 7.dp)
                            Spacer(Modifier.width(6.dp))
                            Text(if (casting) "正在共享" else "未共享", style = typo.bodySmall.copy(color = Color(0xFFE4F1EF)))
                        }
                        Column(Modifier.align(Alignment.BottomStart).padding(if (short) 12.dp else 16.dp)) {
                            Text(
                                deviceName,
                                style = typo.titleMedium.copy(color = Color(0xFFE9F3F2)),
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = if (largeText) Modifier.fillMaxWidth(0.62f) else if (aside) Modifier.fillMaxWidth(0.55f) else Modifier,
                            )
                            Text(
                                when {
                                    casting && host.phase == HostPhase.ACTIVE -> "${host.format?.width ?: 1080}×${host.format?.height ?: 2400} · ${host.fps.toInt().coerceAtLeast(1)} fps"
                                    casting -> "等待观看者加入"
                                    else -> "你的屏幕，准备被点亮"
                                },
                                style = typo.bodySmall.copy(color = Color(0xFF9DB1AF)),
                            )
                        }
                    }
                    Column(Modifier.padding(if (short) 12.dp else 16.dp)) {
                        if (casting) {
                            LumioButton("结束投屏", onStop, Modifier.fillMaxWidth(), danger = true, icon = Icons.Rounded.StopCircle, compact = short)
                            Spacer(Modifier.height(8.dp))
                            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.Center, verticalAlignment = Alignment.CenterVertically) {
                                Icon(Icons.Rounded.Lock, null, tint = colors.inkFaint, modifier = Modifier.size(12.dp))
                                Spacer(Modifier.width(5.dp))
                                Text("只共享这一块屏幕，随时可以结束", style = typo.bodySmall.copy(color = colors.inkFaint), textAlign = TextAlign.Center, modifier = Modifier.weight(1f, fill = false))
                            }
                        } else {
                            LumioButton("开始投屏", onStart, Modifier.fillMaxWidth(), icon = Icons.Rounded.Cast, compact = short)
                            Spacer(Modifier.height(8.dp))
                            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.Center, verticalAlignment = Alignment.CenterVertically) {
                                Icon(Icons.Rounded.Shield, null, tint = colors.inkFaint, modifier = Modifier.size(13.dp))
                                Spacer(Modifier.width(5.dp))
                                Text("每次开始前，系统都会再次询问你的同意", style = typo.bodySmall.copy(color = colors.inkFaint), textAlign = TextAlign.Center)
                            }
                        }
                    }
                }
            }
        }

        val watchers: @Composable () -> Unit = {
            Column {
                SectionTitle("正在观看", trailing = if (viewers.isNotEmpty()) "${viewers.size} 台设备" else null)
                LumioCard(padding = if (viewers.isEmpty()) 8.dp else 16.dp) {
                    if (viewers.isEmpty()) {
                        EmptyHint(Icons.Rounded.People, "还没有人观看", "在另一台设备上打开流光，选择这台手机。\n确认配对码后，画面就会出现在对方屏幕上。")
                    } else {
                        if (host.phase == HostPhase.ACTIVE && host.format != null) {
                            if (largeText) {
                                Text("实时画面", style = typo.bodySmall.copy(color = colors.inkSoft))
                                Row(verticalAlignment = Alignment.Bottom) {
                                    RollingNumber("${host.fps.toInt()}", style = typo.headlineLarge.copy(fontSize = 24.sp, fontWeight = FontWeight.SemiBold), color = colors.ink)
                                    Text(" fps", style = typo.bodySmall.copy(color = colors.inkSoft), modifier = Modifier.padding(bottom = 4.dp))
                                    Spacer(Modifier.width(14.dp))
                                    RollingNumber("%.1f".format(host.sentMbps), style = typo.headlineLarge.copy(fontSize = 24.sp, fontWeight = FontWeight.SemiBold), color = colors.ink)
                                    Text(" Mbps", style = typo.bodySmall.copy(color = colors.inkSoft), modifier = Modifier.padding(bottom = 4.dp))
                                }
                                Spacer(Modifier.height(4.dp))
                                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                                    Text("${host.format?.width ?: 0}×${host.format?.height ?: 0}", style = typo.bodySmall.copy(color = colors.inkFaint, fontWeight = FontWeight.Medium))
                                    Text("${host.format?.codec?.label ?: "H.264"} · 局域网直连", style = typo.bodySmall.copy(color = colors.inkFaint))
                                }
                            } else {
                                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.Bottom) {
                                    Column(Modifier.weight(1f)) {
                                        Text("实时画面", style = typo.bodySmall.copy(color = colors.inkSoft))
                                        Row(verticalAlignment = Alignment.Bottom) {
                                            RollingNumber("${host.fps.toInt()}", style = typo.headlineLarge.copy(fontSize = 24.sp, fontWeight = FontWeight.SemiBold), color = colors.ink)
                                            Text(" fps", style = typo.bodySmall.copy(color = colors.inkSoft), modifier = Modifier.padding(bottom = 4.dp))
                                            Spacer(Modifier.width(14.dp))
                                            RollingNumber("%.1f".format(host.sentMbps), style = typo.headlineLarge.copy(fontSize = 24.sp, fontWeight = FontWeight.SemiBold), color = colors.ink)
                                            Text(" Mbps", style = typo.bodySmall.copy(color = colors.inkSoft), modifier = Modifier.padding(bottom = 4.dp))
                                        }
                                    }
                                    Column(horizontalAlignment = Alignment.End) {
                                        Text("${host.format?.width ?: 0}×${host.format?.height ?: 0}", style = typo.bodySmall.copy(color = colors.inkFaint, fontWeight = FontWeight.Medium))
                                        Text("${host.format?.codec?.label ?: "H.264"} · 局域网直连", style = typo.bodySmall.copy(color = colors.inkFaint))
                                    }
                                }
                            }
                            Spacer(Modifier.height(10.dp))
                            HorizontalDivider(color = colors.line, thickness = 1.dp)
                        }
                        viewers.forEachIndexed { index, name ->
                            val controlling = host.controller != null && host.controller == name
                            Row(Modifier.fillMaxWidth().padding(vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
                                Box(Modifier.size(36.dp).clip(RoundedCornerShape(50)).background(colors.tealWash), contentAlignment = Alignment.Center) {
                                    Text(name.trim().take(1).ifEmpty { "客" }, style = typo.titleMedium.copy(color = colors.teal))
                                }
                                Spacer(Modifier.width(12.dp))
                                Text(name, style = typo.bodyLarge.copy(color = colors.ink, fontWeight = FontWeight.Medium), modifier = Modifier.weight(1f))
                                StatusDot(colors.teal, 7.dp)
                                Spacer(Modifier.width(6.dp))
                                Text(if (controlling) "控制中" else "只看画面", style = typo.bodySmall.copy(color = if (controlling) colors.teal else colors.inkSoft))
                            }
                            if (index < viewers.lastIndex) HorizontalDivider(color = colors.line, thickness = 1.dp)
                        }
                    }
                }
            }
        }

        val permissions: @Composable () -> Unit = {
            Column {
                SectionTitle("可选权限")
                LumioCard(padding = 18.dp) {
                    SettingSwitchRow(
                        title = "允许观看者控制这台手机",
                        description = "关闭时对方只能观看。开启后，已配对的观看者可以点按、滑动、按返回键或输入文字。",
                        checked = settings.allowControl,
                        onChange = onToggleControl,
                        leading = { IconBadge(Icons.Rounded.TouchApp, if (settings.allowControl) colors.teal else colors.inkSoft, 40.dp) },
                    )
                    if (settings.allowControl && fullControl) {
                        Spacer(Modifier.height(6.dp))
                        Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).background(colors.tealWash).padding(12.dp), verticalAlignment = Alignment.CenterVertically) {
                            Icon(Icons.Rounded.CheckCircle, null, tint = colors.teal, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(10.dp))
                            Column(Modifier.weight(1f)) {
                                Text("完整控制已开启", style = typo.bodyMedium.copy(color = colors.ink, fontWeight = FontWeight.Medium))
                                Text("手势实时跟手，所有应用都能操作。手机重启后要在电脑上重新开启。", style = typo.bodySmall.copy(color = colors.inkSoft))
                            }
                        }
                    } else if (settings.allowControl) {
                        Spacer(Modifier.height(6.dp))
                        Row(
                            Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).background(if (accessibilityEnabled) colors.tealWash else colors.surfaceHigh).padding(12.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Icon(if (accessibilityEnabled) Icons.Rounded.CheckCircle else Icons.Rounded.Info, null, tint = if (accessibilityEnabled) colors.teal else colors.amber, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(10.dp))
                            Column(Modifier.weight(1f)) {
                                Text(
                                    if (accessibilityEnabled) "系统“远程控制”服务已开启" else "还需要开启系统的“远程控制”服务",
                                    style = typo.bodyMedium.copy(color = colors.ink, fontWeight = FontWeight.Medium),
                                )
                                if (!accessibilityEnabled) {
                                    Text("在系统设置里找到“流光”并开启。服务只执行观看者的操作，不会读取或上传你的内容。", style = typo.bodySmall.copy(color = colors.inkSoft))
                                }
                            }
                        }
                        if (!accessibilityEnabled) {
                            Spacer(Modifier.height(10.dp))
                            LumioButton("去开启系统服务", onOpenAccessibility, Modifier.fillMaxWidth(), primary = false, compact = true, icon = Icons.Rounded.AccessibilityNew)
                        }
                        Spacer(Modifier.height(8.dp))
                        Text("权限可随时在这里或系统设置里关闭；关闭后立刻退回只读。", style = typo.bodySmall.copy(color = colors.inkFaint))
                        Spacer(Modifier.height(4.dp))
                        Text("微信、QQ 等应用不接受这种方式的点击。用数据线连着电脑时，可以在电脑端的“更多”里开启“完整控制”。", style = typo.bodySmall.copy(color = colors.inkFaint))
                    } else if (accessibilityEnabled) {
                        Spacer(Modifier.height(4.dp))
                        Text("系统“远程控制”服务当前已开启，但上方开关关闭，观看者仍只能观看。", style = typo.bodySmall.copy(color = colors.inkFaint))
                    }
                }
            }
        }

        val shareCard: @Composable () -> Unit = {
            if (onOpenSettings != null) {
                LumioCard(padding = 6.dp, color = colors.surfaceHigh, modifier = Modifier.fillMaxWidth()) {
                    ActionRow(
                        icon = Icons.Rounded.Tune,
                        title = "共享画质与声音",
                        subtitle = "${if (settings.castSize > 0) "最高 ${settings.castSize}p" else "画质跟随观看端"} · ${if (settings.castFps > 0) "最高 ${settings.castFps} fps · " else ""}${if (settings.castAudio) "包含系统声音" else "不共享声音"}",
                        onClick = onOpenSettings,
                        chevron = false,
                    )
                }
            }
        }

        val privacy: @Composable () -> Unit = {
            Row(Modifier.fillMaxWidth().padding(horizontal = 4.dp), verticalAlignment = Alignment.Top) {
                Icon(Icons.Rounded.Lock, null, tint = colors.inkFaint, modifier = Modifier.size(14.dp).padding(top = 1.dp))
                Spacer(Modifier.width(6.dp))
                Text("画面和声音只在你当前的局域网内点对点传输，端到端加密，不经过云端。", style = typo.bodySmall.copy(color = colors.inkFaint), modifier = Modifier.weight(1f))
            }
        }

        Column(listModifier) {
            PageHeader(title = "投屏")
            if (wide) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(24.dp)) {
                    Column(Modifier.weight(1f)) {
                        hero()
                        Spacer(Modifier.height(16.dp))
                        shareCard()
                        if (onOpenSettings != null) Spacer(Modifier.height(14.dp))
                        privacy()
                    }
                    Column(Modifier.weight(1f)) {
                        watchers()
                        Spacer(Modifier.height(18.dp))
                        permissions()
                    }
                }
            } else {
                hero()
                Spacer(Modifier.height(18.dp))
                watchers()
                Spacer(Modifier.height(18.dp))
                permissions()
                if (onOpenSettings != null) {
                    Spacer(Modifier.height(12.dp))
                    shareCard()
                }
                Spacer(Modifier.height(14.dp))
                privacy()
            }
            Spacer(Modifier.height(12.dp))
        }
    }
}

@Composable
private fun LitPhone(casting: Boolean, modifier: Modifier = Modifier) {
    val teal = Color(0xFF39C5BB)
    val bg = Color(0xFF0B1718)
    Box(modifier.width(118.dp).height(184.dp).clip(RoundedCornerShape(22.dp)).background(Color(0xFF102526)).border(2.dp, if (casting) teal else Color(0xFF315253), RoundedCornerShape(22.dp)).padding(6.dp)) {
        // The warm lit display: a calm, abstract dashboard in the opposite of a dark blob.
        val screen = if (casting) Color(0xFFE4F5F1) else Color(0xFFC8DAD6)
        val tile = Color(0xFFFFFFFF)
        val ink = Color(0xFF143B38)
        val accent = Color(0xFF0B8F87)
        Column(Modifier.fillMaxSize().clip(RoundedCornerShape(16.dp)).background(screen).padding(10.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Box(Modifier.size(12.dp).clip(RoundedCornerShape(4.dp)).background(accent))
                Spacer(Modifier.width(5.dp))
                Box(Modifier.width(34.dp).height(5.dp).clip(RoundedCornerShape(2.dp)).background(ink.copy(alpha = 0.8f)))
                Spacer(Modifier.weight(1f))
                Box(Modifier.size(8.dp).clip(RoundedCornerShape(50)).background(ink.copy(alpha = 0.25f)))
            }
            Spacer(Modifier.height(10.dp))
            Row(Modifier.weight(1f), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Box(Modifier.fillMaxWidth().weight(1.3f).clip(RoundedCornerShape(7.dp)).background(tile).padding(6.dp)) {
                        Row(Modifier.align(Alignment.BottomStart).fillMaxSize(), horizontalArrangement = Arrangement.spacedBy(3.dp), verticalAlignment = Alignment.Bottom) {
                            listOf(0.25f, 0.4f, 0.33f, 0.62f, 0.5f, 0.82f).forEachIndexed { i, h ->
                                Box(Modifier.weight(1f).fillMaxHeight(h).clip(RoundedCornerShape(2.dp)).background(if (i == 5) accent else accent.copy(alpha = 0.22f)))
                            }
                        }
                    }
                    Box(Modifier.fillMaxWidth().weight(1f).clip(RoundedCornerShape(7.dp)).background(accent))
                }
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Box(Modifier.fillMaxWidth().weight(1f).clip(RoundedCornerShape(7.dp)).background(accent.copy(alpha = 0.16f)))
                    Box(Modifier.fillMaxWidth().weight(1f).clip(RoundedCornerShape(7.dp)).background(tile))
                    Box(Modifier.fillMaxWidth().weight(0.62f).clip(RoundedCornerShape(7.dp)).background(ink.copy(alpha = 0.82f)))
                }
            }
            Spacer(Modifier.height(8.dp))
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                repeat(4) { i -> Box(Modifier.weight(1f).height(5.dp).clip(RoundedCornerShape(3.dp)).background(if (i == 0) accent else accent.copy(alpha = 0.2f))) }
            }
        }
        // Camera eyelet of the illustrated phone
        Box(Modifier.align(Alignment.TopCenter).padding(top = 2.dp).width(26.dp).height(4.dp).clip(RoundedCornerShape(3.dp)).background(bg))
    }
}
