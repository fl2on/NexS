package com.nexs.link

internal object UiLang {
    val english: Boolean get() = java.util.Locale.getDefault().language == "en"
    fun pick(spanish: String, english: String): String = if (this.english) english else spanish
}
