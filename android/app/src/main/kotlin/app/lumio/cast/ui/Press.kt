package app.lumio.cast.ui

import androidx.compose.animation.core.animate
import androidx.compose.foundation.Indication
import androidx.compose.foundation.LocalIndication
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.waitForUpOrCancellation
import androidx.compose.foundation.indication
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.runtime.Composable
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.semantics.Role
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch

/**
 * How far something is pressed in. Inside a list clickable holds a press back for 100 ms and never shows a quick tap; this answers in the frame of the
 * touch. Only the layer reads [scale], so a press composes nothing.
 */
@Stable
class Press internal constructor(private val scope: CoroutineScope, internal val motion: LumioMotion) {
    var scale by mutableFloatStateOf(1f)
        private set
    var held by mutableStateOf(false)
        private set
    private var back: Job? = null

    internal fun down() {
        back?.cancel()
        held = true
        scale = motion.pressScale
    }

    internal fun up() {
        held = false
        back = scope.launch { animate(scale, 1f, animationSpec = motion.press()) { value, _ -> scale = value } }
    }
}

@Composable
fun rememberPress(): Press {
    val scope = rememberCoroutineScope()
    val motion = LocalLumioMotion.current
    return remember(scope, motion) { Press(scope, motion) }
}

/** Watches the finger. Goes behind clickable, so that a button inside has taken the touch before, and before [pressLayer], where nothing shrinks. */
fun Modifier.pressInput(press: Press, enabled: Boolean = true): Modifier = pointerInput(press, enabled) {
    if (enabled) awaitEachGesture {
        val down = awaitFirstDown(requireUnconsumed = false)
        // Taken already: by a button inside, or by a list that this touch brings to a stop.
        if (down.isConsumed) return@awaitEachGesture
        press.down()
        // Also ends when the list takes the finger over to scroll.
        try { waitForUpOrCancellation() } finally { press.up() }
    }
}

/** Shows the press. Without motion it is a little paler instead of smaller. */
fun Modifier.pressLayer(press: Press, shape: Shape? = null, origin: TransformOrigin = TransformOrigin.Center): Modifier = graphicsLayer {
    if (press.motion.reduceMotion) alpha = 1f - (1f - press.scale) * 5f
    else { scaleX = press.scale; scaleY = press.scale }
    transformOrigin = origin
    if (shape != null) { this.shape = shape; clip = true }
}

/** A button, card, tile or row of this [shape]: clickable, with the press of this app. */
@Composable
fun Modifier.pressable(
    shape: Shape, enabled: Boolean = true, role: Role? = null, indication: Indication? = LocalIndication.current, onClick: () -> Unit,
): Modifier {
    val press = rememberPress()
    val source = remember { MutableInteractionSource() }
    return clickable(source, null, enabled, role = role, onClick = onClick).pressInput(press, enabled).pressLayer(press, shape).indication(source, indication)
}
