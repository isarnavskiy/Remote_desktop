package com.remotedesk.client.input

import android.content.Context
import android.text.InputType
import android.util.AttributeSet
import android.view.KeyEvent
import android.view.View
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import android.view.inputmethod.InputMethodManager

/**
 * Невидимое «поле ввода» для экранной клавиатуры. Всё, что набирается, сразу уходит на ПК.
 * Подсказки отключены: иначе Samsung Keyboard держит слово в режиме «composing»
 * и отправляет его целиком в конце. На случай, если клавиатура всё равно так делает,
 * composing-текст отслеживается и отправляется разницей.
 */
class KeyboardInputView @JvmOverloads constructor(
    context: Context, attrs: AttributeSet? = null,
) : View(context, attrs) {

    interface Sink {
        fun onText(text: String)
        fun onBackspace(count: Int)
        fun onDelete(count: Int)
        fun onKeyEvent(event: KeyEvent): Boolean
    }

    var sink: Sink? = null

    init {
        isFocusable = true
        isFocusableInTouchMode = true
    }

    override fun onCheckIsTextEditor() = true

    override fun onCreateInputConnection(outAttrs: EditorInfo): InputConnection {
        outAttrs.inputType = InputType.TYPE_CLASS_TEXT or
            InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS or
            InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD
        outAttrs.imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI or EditorInfo.IME_FLAG_NO_FULLSCREEN or
            EditorInfo.IME_ACTION_NONE
        return Connection()
    }

    fun show() {
        requestFocus()
        val imm = context.getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        imm.showSoftInput(this, InputMethodManager.SHOW_IMPLICIT)
    }

    fun hide() {
        val imm = context.getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        imm.hideSoftInputFromWindow(windowToken, 0)
    }

    private inner class Connection : BaseInputConnection(this@KeyboardInputView, false) {
        private var composing = ""

        override fun commitText(text: CharSequence, newCursorPosition: Int): Boolean {
            val s = text.toString()
            if (composing.isNotEmpty()) {
                replaceComposing(s)
                composing = ""
            } else if (s.isNotEmpty()) {
                sink?.onText(s)
            }
            return true
        }

        override fun setComposingText(text: CharSequence, newCursorPosition: Int): Boolean {
            replaceComposing(text.toString())
            composing = text.toString()
            return true
        }

        override fun finishComposingText(): Boolean {
            composing = ""
            return true
        }

        override fun deleteSurroundingText(beforeLength: Int, afterLength: Int): Boolean {
            if (beforeLength > 0) sink?.onBackspace(beforeLength)
            if (afterLength > 0) sink?.onDelete(afterLength)
            return true
        }

        override fun sendKeyEvent(event: KeyEvent): Boolean = sink?.onKeyEvent(event) ?: false

        override fun performEditorAction(actionCode: Int): Boolean {
            sink?.onText("\n")
            return true
        }

        /** Отправляет на ПК минимальную разницу между старым и новым composing-текстом. */
        private fun replaceComposing(newText: String) {
            var common = 0
            while (common < composing.length && common < newText.length && composing[common] == newText[common]) common++
            val toDelete = composing.length - common
            if (toDelete > 0) sink?.onBackspace(toDelete)
            if (common < newText.length) sink?.onText(newText.substring(common))
        }
    }
}
