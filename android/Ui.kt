package com.nexs.link

import android.content.Context
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import kotlin.math.roundToInt

/**
 * NexS's palette and the few drawing helpers every screen shares. Dark only: the app lives next to
 * a PC at night as often as not. The accent follows the wallpaper (Material You) on Android 12+.
 */
object Ui {
    const val BG = 0xff0e1013.toInt()
    const val SURFACE = 0xff181b1f.toInt()
    const val SURFACE_HIGH = 0xff22262b.toInt()
    const val OUTLINE = 0xff2e3338.toInt()
    const val TEXT = 0xffe8eaed.toInt()
    const val MUTED = 0xff9aa0a6.toInt()
    const val WARN = 0xffffc94a.toInt()
    const val DOWN = 0xff3ddc84.toInt()
    const val UP = 0xffffc94a.toInt()
    var ACCENT = 0xff3ddc84.toInt()
    var ON_ACCENT = 0xff00210e.toInt()
    var PILL = 0xff1f4d33.toInt()

    val MEDIUM: Typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL)

    fun load(context: Context) {
        if (android.os.Build.VERSION.SDK_INT >= 31) {
            ACCENT = context.getColor(android.R.color.system_accent1_200)
            ON_ACCENT = context.getColor(android.R.color.system_accent1_800)
            PILL = context.getColor(android.R.color.system_accent1_700)
        }
    }

    /** The accent at low opacity: tints a selected card without hiding its text. */
    fun soft(alpha: Int = 0x24) = (ACCENT and 0x00ffffff) or (alpha shl 24)

    fun Context.dp(size: Int) = (size * resources.displayMetrics.density).roundToInt()

    fun Context.shape(color: Int, radius: Int, stroke: Int = 0, strokeWidth: Int = 0) = GradientDrawable().apply {
        cornerRadius = dp(radius).toFloat()
        setColor(color)
        if (strokeWidth > 0) setStroke(dp(strokeWidth), stroke)
    }

    fun Context.dot(color: Int) = GradientDrawable().apply {
        shape = GradientDrawable.OVAL
        setColor(color)
    }
}
