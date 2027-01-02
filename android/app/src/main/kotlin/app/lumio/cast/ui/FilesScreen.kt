package app.lumio.cast.ui

import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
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
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import app.lumio.cast.files.UriOutgoingFile
import app.lumio.core.FileProgress
import app.lumio.core.RemoteDevice
import kotlin.math.roundToInt

fun formatFileSize(bytes: Long): String {
    if (bytes < 0) return ""
    if (bytes < 1024) return "$bytes B"
    val kb = bytes / 1024.0
    if (kb < 1024) return "%.1f KB".format(kb)
    val mb = kb / 1024.0
    if (mb < 1024) return "%.1f MB".format(mb)
    return "%.2f GB".format(mb / 1024.0)
}

@Composable
private fun FileRow(transfer: FileProgress, onCancel: () -> Unit) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    val progress = if (transfer.size > 0) (transfer.done.toFloat() / transfer.size).coerceIn(0f, 1f) else 0f
    val failed = transfer.error != null
    val done = transfer.finished
    Column(Modifier.fillMaxWidth().padding(vertical = 10.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            IconBadge(
                if (transfer.incoming) Icons.Rounded.FileDownload else Icons.Rounded.FileUpload,
                if (failed) colors.coral else colors.teal, 38.dp,
            )
            Spacer(Modifier.width(12.dp))
            Column(Modifier.weight(1f)) {
                Text(transfer.name, style = typo.bodyLarge.copy(color = colors.ink, fontWeight = FontWeight.Medium), maxLines = 1, overflow = TextOverflow.Ellipsis)
                Spacer(Modifier.height(2.dp))
                Text(
                    buildString {
                        append(if (transfer.incoming) "来自 " else "发送给 ")
                        append(transfer.peer.ifBlank { "附近设备" })
                        if (transfer.size > 0) { append(" · "); append(formatFileSize(transfer.size)) }
                    },
                    style = typo.bodySmall.copy(color = colors.inkSoft), maxLines = 1, overflow = TextOverflow.Ellipsis,
                )
            }
            if (!done && !failed) {
                Text("取消", style = typo.bodySmall.copy(color = colors.inkSoft, fontWeight = FontWeight.Medium), modifier = Modifier.clip(RoundedCornerShape(8.dp)).clickable(onClick = onCancel).padding(horizontal = 8.dp, vertical = 8.dp))
            } else if (!failed) {
                Icon(Icons.Rounded.CheckCircle, "已完成", tint = colors.teal, modifier = Modifier.size(20.dp))
            } else {
                Icon(Icons.Rounded.ErrorOutline, "失败", tint = colors.coral, modifier = Modifier.size(20.dp))
            }
        }
        Spacer(Modifier.height(10.dp))
        when {
            failed -> Text(transfer.error ?: "传输失败", style = typo.bodySmall.copy(color = colors.coral))
            done -> Text(
                when {
                    transfer.incoming && transfer.location?.isNotBlank() == true -> "已保存到 ${transfer.location}"
                    transfer.incoming -> "已保存到 下载/Lumio"
                    else -> "已发送"
                },
                style = typo.bodySmall.copy(color = colors.inkSoft),
            )
            else -> Row(verticalAlignment = Alignment.CenterVertically) {
                val shown = animateFloatAsState(progress, LocalLumioMotion.current.follow(), label = "file-progress")
                LinearProgressIndicator(
                    progress = { shown.value }, modifier = Modifier.weight(1f).height(5.dp).clip(RoundedCornerShape(50)),
                    color = colors.teal, trackColor = colors.tealWash, drawStopIndicator = {},
                )
                Spacer(Modifier.width(10.dp))
                RollingNumber("${(progress * 100).roundToInt()}%", style = typo.bodySmall.copy(fontWeight = FontWeight.SemiBold), color = colors.ink)
            }
        }
    }
}

/**
 * 文件: pick or share files to a trusted nearby device, follow every transfer and open what arrived.
 * Received files are published by MediaFileStore into Download/Lumio via MediaStore.
 */
@Composable
fun FilesScreen(
    transfers: List<FileProgress>,
    pendingFiles: List<UriOutgoingFile>,
    devices: List<RemoteDevice>,
    notice: String? = null,
    allowFiles: Boolean = true,
    onPickFiles: () -> Unit = {},
    onSendTo: (RemoteDevice) -> Unit = {},
    onCancelPending: () -> Unit = {},
    onCancelTransfer: (String) -> Unit = {},
    onClearTransfers: () -> Unit = {},
    onDismissNotice: () -> Unit = {},
    modifier: Modifier = Modifier,
    contentPadding: PaddingValues = PaddingValues(horizontal = 20.dp, vertical = 8.dp),
) {
    val colors = LocalLumioColors.current
    val typo = MaterialTheme.typography
    val targets = remember(devices) { devices.filter { it.trusted && it.online && (it.acceptsSessions || it.kind.handheld) } }
    Box(modifier.fillMaxSize()) {
    Column(Modifier.align(Alignment.TopCenter).widthIn(max = 720.dp).fillMaxSize().verticalScroll(rememberScrollState()).padding(contentPadding)) {
        PageHeader(title = "文件")
        if (notice != null) {
            Row(
                Modifier.fillMaxWidth().padding(bottom = 12.dp).clip(RoundedCornerShape(8.dp)).background(colors.tealWash).padding(12.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Icon(Icons.Rounded.Info, null, tint = colors.teal, modifier = Modifier.size(18.dp))
                Spacer(Modifier.width(8.dp))
                Text(notice, style = typo.bodyMedium.copy(color = colors.ink), modifier = Modifier.weight(1f))
                Icon(Icons.Rounded.Close, "关闭提示", tint = colors.inkSoft, modifier = Modifier.size(18.dp).clip(RoundedCornerShape(50)).clickable(onClick = onDismissNotice).padding(2.dp))
            }
        }
        // Send card
        LumioCard(padding = 18.dp) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                IconBadge(Icons.Rounded.Send, colors.teal, 46.dp)
                Spacer(Modifier.width(14.dp))
                Column(Modifier.weight(1f)) {
                    Text("发给附近的设备", style = typo.titleMedium.copy(color = colors.ink))
                    Spacer(Modifier.height(2.dp))
                    Text("照片、文档、压缩包都可以直接发送。\n原图原文件直传，不压缩画质。", style = typo.bodySmall.copy(color = colors.inkSoft, lineHeight = 18.sp))
                }
            }
            Spacer(Modifier.height(14.dp))
            LumioButton("选择文件发送", onPickFiles, Modifier.fillMaxWidth(), icon = Icons.Rounded.FileUpload)
            Spacer(Modifier.height(8.dp))
            Text("也可以在其他应用里点“分享” → 流光，文件会先来到这里。", style = typo.bodySmall.copy(color = colors.inkFaint))
        }

        if (pendingFiles.isNotEmpty()) {
            Spacer(Modifier.height(14.dp))
            SectionTitle("准备发送", trailing = "${pendingFiles.size} 个文件")
            LumioCard(padding = 18.dp, color = colors.surfaceHigh) {
                pendingFiles.forEach { file ->
                    Row(Modifier.fillMaxWidth().padding(vertical = 5.dp), verticalAlignment = Alignment.CenterVertically) {
                        Icon(Icons.Rounded.InsertDriveFile, null, tint = colors.inkSoft, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(9.dp))
                        Text(file.name, style = typo.bodyMedium.copy(color = colors.ink, fontWeight = FontWeight.Medium), maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
                        Spacer(Modifier.width(8.dp))
                        Text(formatFileSize(file.size), style = typo.bodySmall.copy(color = colors.inkFaint).merge(tabular))
                    }
                }
                Spacer(Modifier.height(10.dp))
                HorizontalDivider(color = colors.line, thickness = 1.dp)
                Spacer(Modifier.height(10.dp))
                if (targets.isEmpty()) {
                    Text("暂无可直接发送的已配对设备。先回到“设备”完成配对，或请对方保持在线。", style = typo.bodySmall.copy(color = colors.inkSoft))
                } else {
                    Text("发送到", style = typo.bodySmall.copy(color = colors.inkSoft, fontWeight = FontWeight.SemiBold))
                    Spacer(Modifier.height(6.dp))
                    targets.forEach { device ->
                        Row(Modifier.fillMaxWidth().padding(vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
                            Icon(
                                when (device.kind) { app.lumio.core.DeviceKind.PC -> Icons.Rounded.Computer; app.lumio.core.DeviceKind.LAPTOP -> Icons.Rounded.Laptop; app.lumio.core.DeviceKind.PHONE -> Icons.Rounded.PhoneAndroid; app.lumio.core.DeviceKind.TABLET -> Icons.Rounded.Tablet },
                                null, tint = colors.teal, modifier = Modifier.size(20.dp),
                            )
                            Spacer(Modifier.width(10.dp))
                            Text(device.name, style = typo.bodyLarge.copy(color = colors.ink), modifier = Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
                            LumioButton("发送", { onSendTo(device) }, compact = true)
                        }
                    }
                }
                Spacer(Modifier.height(4.dp))
                LumioButton("不发送了", onCancelPending, Modifier.fillMaxWidth(), primary = false, compact = true)
            }
        }

        if (!allowFiles) {
            Spacer(Modifier.height(14.dp))
            Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp)).background(if (colors.dark) Color(0xFF2B2314) else Color(0xFFFBF1DD)).padding(14.dp), verticalAlignment = Alignment.CenterVertically) {
                Icon(Icons.Rounded.Info, null, tint = colors.amber, modifier = Modifier.size(18.dp))
                Spacer(Modifier.width(10.dp))
                Text("文件接收已关闭，别人暂时不能发送文件给你。可在“设置”中重新开启。", style = typo.bodySmall.copy(color = colors.ink), modifier = Modifier.weight(1f))
            }
        }

        Spacer(Modifier.height(18.dp))
        SectionTitle("传输记录")
        LumioCard(padding = if (transfers.isEmpty()) 8.dp else 18.dp) {
            if (transfers.isEmpty()) {
                EmptyHint(Icons.Rounded.FolderOpen, "还没有传输", "选择文件发送给附近设备；别人发给你的文件，会安全地出现在这里并保存到“下载/Lumio”。")
            } else {
                transfers.forEachIndexed { index, t ->
                    // By file and not by place: a new one on top must not take over the bar of the one below.
                    key(t.key) { FileRow(t, onCancel = { onCancelTransfer(t.key) }) }
                    if (index < transfers.lastIndex) HorizontalDivider(color = colors.line, thickness = 1.dp)
                }
                if (transfers.none { !it.finished && it.error == null }) {
                    Spacer(Modifier.height(8.dp))
                    Text("清除记录", style = typo.bodySmall.copy(color = colors.inkSoft, fontWeight = FontWeight.Medium), modifier = Modifier.clip(RoundedCornerShape(8.dp)).clickable(onClick = onClearTransfers).padding(horizontal = 6.dp, vertical = 8.dp))
                }
            }
        }
        Spacer(Modifier.height(12.dp))
        Row(Modifier.fillMaxWidth().padding(horizontal = 4.dp), verticalAlignment = Alignment.Top) {
            Icon(Icons.Rounded.FolderOpen, null, tint = colors.inkFaint, modifier = Modifier.size(14.dp))
            Spacer(Modifier.width(6.dp))
            Text("收到的文件保存在系统“下载/Lumio”文件夹，可在文件管理器或系统下载通知里打开。", style = typo.bodySmall.copy(color = colors.inkFaint), modifier = Modifier.weight(1f))
        }
        Spacer(Modifier.height(12.dp))
    }
    }
}
