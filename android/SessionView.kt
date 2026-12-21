package com.nexs.link

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.graphics.Typeface
import android.os.SystemClock
import android.text.format.Formatter
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import java.util.Locale
import kotlin.math.roundToInt

/** Live download/upload speed with a small chart, and the session's total and duration. */
class SessionView(context: Context) : LinearLayout(context) {
    private val down: TextView
    private val up: TextView
    private val totals: TextView
    private val chart: Chart
    private var previous: UsbProxy? = null
    private var sampleTime = 0L
    private var received = 0L
    private var sent = 0L

    init {
        orientation = VERTICAL
        val rates = LinearLayout(context)
        down = metric(rates, UiLang.pick("Descarga", "Download"), Ui.DOWN)
        up = metric(rates, UiLang.pick("Subida", "Upload"), Ui.UP)
        addView(rates)
        chart = Chart(context)
        addView(chart, LayoutParams(LayoutParams.MATCH_PARENT, (74 * resources.displayMetrics.density).roundToInt()))
        totals = TextView(context).apply {
            setTextColor(Ui.MUTED)
            textSize = 14f
        }
        addView(totals)
        visibility = GONE
    }

    private fun metric(row: LinearLayout, label: String, color: Int): TextView {
        val column = LinearLayout(context).apply { orientation = VERTICAL }
        column.addView(TextView(context).apply {
            text = label
            setTextColor(color)
            textSize = 14f
        })
        val value = TextView(context).apply {
            textSize = 22f
            setAutoSizeTextTypeUniformWithConfiguration(12, 22, 1, android.util.TypedValue.COMPLEX_UNIT_SP)
            setTextColor(Ui.TEXT)
            typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL)
        }
        column.addView(value)
        row.addView(column, LayoutParams(0, LayoutParams.WRAP_CONTENT, 1f))
        return value
    }

    fun update(proxy: UsbProxy?) {
        if (proxy == null || !proxy.connected() || proxy.started == 0L) {
            previous = null
            visibility = GONE
            return
        }
        visibility = VISIBLE
        val now = SystemClock.elapsedRealtime()
        val incoming = proxy.downloaded.get()
        val outgoing = proxy.uploaded.get()
        if (previous !== proxy || now - sampleTime > 4000) {
            chart.clear()
            down.text = "—"
            up.text = "—"
        } else if (now > sampleTime) {
            val factor = 0.008f / (now - sampleTime)
            val inbound = (incoming - received) * factor
            val outbound = (outgoing - sent) * factor
            down.text = String.format(Locale.getDefault(), "%.2f Mb/s", inbound)
            up.text = String.format(Locale.getDefault(), "%.2f Mb/s", outbound)
            chart.add(inbound, outbound)
        }
        val seconds = (now - proxy.started) / 1000
        totals.text = String.format(Locale.getDefault(), UiLang.pick("%s transferidos   ·   %02d:%02d:%02d", "%s transferred   ·   %02d:%02d:%02d"),
            Formatter.formatShortFileSize(context, incoming + outgoing), seconds / 3600, seconds / 60 % 60, seconds % 60)
        previous = proxy
        sampleTime = now
        received = incoming
        sent = outgoing
    }

    private class Chart(context: Context) : View(context) {
        private val samples = Array(2) { FloatArray(40) }
        private val pen = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            style = Paint.Style.STROKE
            strokeJoin = Paint.Join.ROUND
            strokeCap = Paint.Cap.ROUND
            strokeWidth = 2 * context.resources.displayMetrics.density
        }
        private val path = Path()

        init { importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_NO }

        fun clear() {
            samples.forEach { it.fill(0f) }
            invalidate()
        }

        fun add(down: Float, up: Float) {
            for (line in samples) System.arraycopy(line, 1, line, 0, line.size - 1)
            samples[0][39] = down
            samples[1][39] = up
            invalidate()
        }

        override fun onDraw(canvas: Canvas) {
            var peak = 0.1f
            for (line in samples) for (value in line) peak = maxOf(peak, value)
            val base = height * 0.84f
            samples.forEachIndexed { index, line ->
                pen.color = if (index == 0) Ui.DOWN else Ui.UP
                path.reset()
                for (i in line.indices) {
                    val y = base - line[i] / peak * height * 0.70f
                    if (i == 0) path.moveTo(0f, y) else path.lineTo(width.toFloat() * i / (line.size - 1), y)
                }
                canvas.drawPath(path, pen)
            }
        }
    }
}
