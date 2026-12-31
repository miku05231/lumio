package app.lumio.core

/**
 * Bitrate and FEC share from the viewer's statistics (PROTOCOL.md 5). One call per report
 * plus [congested]; no clocks, no threads. The same integer arithmetic runs in
 * RateController.cs on Windows, and both sides replay docs/rate-vectors.json in their tests.
 *
 * The bitrate is a wire budget in kbit/s, FEC parity included. A bad report falls at once to
 * what really arrived (or by a fifth when there is no arrival figure), remembers the rate that
 * was offered when the link went bad, and climbs back quickly to a little below it; above the
 * measured capacity it only probes gently. A single lost-frame second without delay is plain
 * loss: raise FEC and keep the rate. A viewer's render wait (queueMs) is in the report but
 * never moves the rate: waiting for the display is not congestion on the link. What arrived
 * only measures the link when the link was in use: when the shards the report offers are under
 * 60% of the rate that report belongs to, RTT delay changes nothing by itself, and only
 * lost-frame seconds in a row cut: by a fifth, never below 1.5x what was offered, without
 * learning a capacity. The remembered failure rate is forgotten after [FORGET_SECONDS] quiet
 * reports, so the controller can explore again when a network changes.
 */
class RateController(maxKbps: Int, automatic: Boolean = true) {
    data class Report(
        val framesOk: Long, val framesLost: Long, val shardsLost: Long, val shardsTotal: Long,
        val queueMs: Double, val decodeMs: Double, val rttMs: Double,
    )

    private var _automatic: Boolean = automatic
    private var _maxKbps: Int = maxKbps
    /** Wire budget in kbit/s, FEC parity included. */
    var kbps: Int = 0
        private set
    var fecPercent: Int = INITIAL_FEC_PERCENT
        private set
    var lossPercent: Double = 0.0
        private set
    /** Rate offered when the link last went bad; 0 when none is remembered. */
    var rememberedKbps: Int = 0
        private set
    /** Wire rate measured at the last overloaded report; 0 when unknown. */
    var measuredKbps: Int = 0
        private set

    var automatic: Boolean
        get() = _automatic
        set(value) { reset(_maxKbps, value) }

    var maxKbps: Int
        get() = _maxKbps
        set(value) { reset(value, _automatic) }

    private var _baseRtt = Double.MAX_VALUE
    private var _lastRtt = 0.0
    private var _thinBad = 0
    private var _spike = 0
    private var _bad = 0
    private var _quiet = 0
    private var _failKbps = 0
    private var _capKbps = 0
    private var _aboveCap = 0
    private var _hist1 = 0
    private var _hist2 = 0

    init { reset(maxKbps, automatic) }

    private fun reset(maximum: Int, auto: Boolean) {
        _automatic = auto
        _maxKbps = maximum.coerceIn(if (auto) FLOOR else MIN_MANUAL, MAX_MANUAL)
        kbps = _maxKbps
        _thinBad = 0
        _spike = 0
        _bad = 0
        _quiet = 0
        _failKbps = 0
        _capKbps = 0
        _aboveCap = 0
        _hist1 = _maxKbps
        _hist2 = _maxKbps
    }

    /** The payload rate handed to the encoder: wire budget minus audio and FEC, never below 1 Mbit/s. */
    fun encoderKbps(audio: Boolean): Int = encoderFor(kbps, fecPercent, audio)

    companion object {
        const val FLOOR = 2_000
        const val MIN_MANUAL = 500
        const val MAX_MANUAL = 500_000
        const val MIN_FEC_PERCENT = 5
        const val MAX_FEC_PERCENT = 40
        /** Share of the wire budget spent on protection before the first report. */
        const val INITIAL_FEC_PERCENT = 10
        /** Quiet reports after which the remembered failure rate is forgotten. */
        const val FORGET_SECONDS = 20
        private const val SHARD_BYTES = 1400L

        /** Payload rate for a wire budget, the same conversion as RateController.EncoderFor on Windows. */
        fun encoderFor(kbps: Int, fecPercent: Int, audio: Boolean): Int {
            var budget = (kbps - if (audio) 160 else 0).toLong()
            if (budget < 0) budget = 0
            val encoder = budget * 100 / (100 + fecPercent)
            return encoder.coerceAtLeast(1_000).toInt()
        }
    }

    /** One report per second. Returns true when bitrate or FEC share changed. */
    fun onReport(r: Report): Boolean {
        val framesOk = r.framesOk.coerceAtLeast(0)
        val framesLost = r.framesLost.coerceAtLeast(0)
        val shardsLost = r.shardsLost.coerceAtLeast(0)
        val shardsTotal = r.shardsTotal.coerceAtLeast(0)
        var queueMs = r.queueMs
        var rttMs = r.rttMs
        if (!queueMs.isFinite() || queueMs < 0) queueMs = 0.0
        if (!rttMs.isFinite() || rttMs < 0) rttMs = 0.0

        val before = kbps
        val air = _hist2
        val frames = framesOk + framesLost
        val loss = if (shardsTotal > 0) (shardsLost.toDouble() / shardsTotal).coerceIn(0.0, 1.0) else 0.0
        lossPercent = loss * 100.0

        // Protection follows shard loss: up at once, down one point per quiet second.
        val wanted = ((loss * 300.0).toInt() + MIN_FEC_PERCENT).coerceIn(MIN_FEC_PERCENT, MAX_FEC_PERCENT)
        val fec = if (wanted > fecPercent) wanted else maxOf(wanted, fecPercent - 1)
        var changed = fec != fecPercent
        fecPercent = fec

        // RTT well above the quiet baseline and not falling means a queue is building or standing
        // on the path. A falling RTT is a queue draining after a cut: do not cut again for it.
        // queueMs is the viewer's wait for its display; it is deliberately not read here.
        if (rttMs > 0) _baseRtt = minOf(_baseRtt * 1.02, rttMs)
        val rising = _lastRtt == 0.0 || rttMs + 0.05 >= _lastRtt
        val delay = rttMs > 0 && rttMs > _baseRtt + maxOf(8.0, _baseRtt * 0.5) && rising
        _lastRtt = rttMs
        val framesBad = frames > 0 && framesLost * 20 > frames

        if (!_automatic) {
            if (kbps != _maxKbps) { kbps = _maxKbps; changed = true }
            shift()
            return changed
        }

        val low = minOf(FLOOR, _maxKbps)
        var arrived = 0L
        var offered = 0L
        if (shardsTotal > 0) {
            offered = shardsTotal * SHARD_BYTES * 8 / 1000
            if (shardsLost < shardsTotal) arrived = (shardsTotal - shardsLost) * SHARD_BYTES * 8 / 1000
        }

        // A report whose shards are under 60% of the rate it belongs to comes from a link
        // that was mostly idle: neither its arrival figure nor an RTT jump says anything
        // about a queue of ours.
        val thin = air > 0 && offered * 100L < air.toLong() * 60
        if (thin) {
            _spike = 0
            if (framesBad) {
                _thinBad++
                if (_thinBad >= 2) {
                    _thinBad = 0
                    if (before > _failKbps) _failKbps = before
                    _bad++
                    _quiet = 0
                    _aboveCap = 0
                    var target = before * 4L / 5L
                    val fromOffered = offered * 3L / 2L
                    if (target < fromOffered) target = fromOffered
                    if (target < low) target = low.toLong()
                    if (target > _maxKbps) target = _maxKbps.toLong()
                    kbps = target.toInt()
                    shift()
                    return changed || before != kbps
                }
                // One lost-frame second while the link is mostly idle does not cut the rate.
                shift()
                return changed
            }
            _thinBad = 0
            // A clean mostly-idle second: delay is ignored, growth and forgetting still happen.
        } else {
            _thinBad = 0
            if (framesBad && !delay && shardsLost > 0) {
                // Plain loss, no delay: raise protection, keep the rate once.
                // Two such seconds in a row, or a rate that is already marked bad, are not forgiven.
                if (_spike == 0 && _bad == 0) {
                    _spike = 1
                    shift()
                    return changed
                }
                _spike = 0
            } else _spike = 0

            val bad = framesBad || delay
            if (bad) {
                // An RTT spike with no picture or shard loss to speak of is a precautionary cut:
                // it neither marks the rate as failed nor measures a capacity, so the rate can
                // return quickly once the spike has passed.
                val lossy = framesBad || (shardsTotal > 0 && shardsLost * 50 > shardsTotal)
                if (lossy && before > _failKbps) _failKbps = before
                _bad++
                _quiet = 0
                _aboveCap = 0
                var target: Long
                if (shardsLost > 0 && arrived > 0) {
                    target = arrived * 88 / 100
                    if (lossy) _capKbps = arrived.coerceAtMost(Int.MAX_VALUE.toLong()).toInt()
                } else if (delay && offered > 0 && offered * 100 >= before.toLong() * 70) {
                    // Queueing delay but no drops yet: every sent shard arrived, so what arrived is what was carried.
                    target = offered * 88 / 100
                } else target = before * 4L / 5L
                if (target > before) target = before.toLong()
                if (target < low) target = low.toLong()
                if (target > _maxKbps) target = _maxKbps.toLong()
                kbps = target.toInt()
                shift()
                return changed || before != kbps
            }
        }

        _bad = 0
        _quiet++
        if (_quiet >= FORGET_SECONDS) { _failKbps = 0; _capKbps = 0; _aboveCap = 0 }
        // Two clean seconds offered above the measured capacity mean the link has changed.
        if (_capKbps > 0 && air > _capKbps) _aboveCap++ else _aboveCap = 0
        if (_aboveCap >= 2) { _capKbps = 0; _aboveCap = 0 }

        var ceiling = _maxKbps.toLong()
        if (_failKbps > 0) {
            val c = _failKbps.toLong() * 95 / 100
            if (c < ceiling) ceiling = c
        }
        if (ceiling < low) ceiling = low.toLong()
        val b = kbps.toLong()
        if (b < ceiling) {
            var fastBelow = ceiling
            if (_capKbps > 0) {
                val c = _capKbps.toLong() * 85 / 100
                if (c < fastBelow) fastBelow = c
            }
            var next = if (b < fastBelow) b * 130 / 100 else {
                var step = b * 1 / 100
                if (step < 100) step = 100
                b + step
            }
            if (next > ceiling) next = ceiling
            if (next > _maxKbps) next = _maxKbps.toLong()
            if (next > b) kbps = next.toInt()
        }
        kbps = kbps.coerceIn(low, _maxKbps)
        shift()
        return changed || before != kbps
    }

    /** The sender had to empty its queue: the network takes less than is being sent. */
    fun congested(): Boolean {
        if (!_automatic) return false
        val before = kbps
        val low = minOf(FLOOR, _maxKbps)
        if (before <= low) return false
        if (before > _failKbps) _failKbps = before
        _bad++
        _quiet = 0
        _spike = 0
        _aboveCap = 0
        var target = before * 4L / 5L
        if (target < low) target = low.toLong()
        kbps = target.toInt()
        return before != kbps
    }

    private fun shift() {
        _hist2 = _hist1
        _hist1 = kbps
    }
}
