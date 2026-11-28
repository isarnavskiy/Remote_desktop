package com.remotedesk.client.input

import android.view.KeyEvent

/** Коды клавиш Android → виртуальные коды Windows (VK_*). */
object KeyMap {
    const val VK_BACK = 0x08
    const val VK_TAB = 0x09
    const val VK_RETURN = 0x0D
    const val VK_ESCAPE = 0x1B
    const val VK_SPACE = 0x20
    const val VK_PRIOR = 0x21
    const val VK_NEXT = 0x22
    const val VK_END = 0x23
    const val VK_HOME = 0x24
    const val VK_LEFT = 0x25
    const val VK_UP = 0x26
    const val VK_RIGHT = 0x27
    const val VK_DOWN = 0x28
    const val VK_SNAPSHOT = 0x2C
    const val VK_INSERT = 0x2D
    const val VK_DELETE = 0x2E
    const val VK_LWIN = 0x5B
    const val VK_F1 = 0x70
    const val VK_LSHIFT = 0xA0
    const val VK_LCONTROL = 0xA2
    const val VK_LMENU = 0xA4 // Alt

    private val map: Map<Int, Int> = buildMap {
        for (i in 0..25) put(KeyEvent.KEYCODE_A + i, 0x41 + i)
        for (i in 0..9) put(KeyEvent.KEYCODE_0 + i, 0x30 + i)
        for (i in 0..11) put(KeyEvent.KEYCODE_F1 + i, VK_F1 + i)
        for (i in 0..9) put(KeyEvent.KEYCODE_NUMPAD_0 + i, 0x60 + i)
        put(KeyEvent.KEYCODE_ENTER, VK_RETURN)
        put(KeyEvent.KEYCODE_NUMPAD_ENTER, VK_RETURN)
        put(KeyEvent.KEYCODE_DEL, VK_BACK)
        put(KeyEvent.KEYCODE_FORWARD_DEL, VK_DELETE)
        put(KeyEvent.KEYCODE_TAB, VK_TAB)
        put(KeyEvent.KEYCODE_SPACE, VK_SPACE)
        put(KeyEvent.KEYCODE_ESCAPE, VK_ESCAPE)
        put(KeyEvent.KEYCODE_DPAD_LEFT, VK_LEFT)
        put(KeyEvent.KEYCODE_DPAD_UP, VK_UP)
        put(KeyEvent.KEYCODE_DPAD_RIGHT, VK_RIGHT)
        put(KeyEvent.KEYCODE_DPAD_DOWN, VK_DOWN)
        put(KeyEvent.KEYCODE_MOVE_HOME, VK_HOME)
        put(KeyEvent.KEYCODE_MOVE_END, VK_END)
        put(KeyEvent.KEYCODE_PAGE_UP, VK_PRIOR)
        put(KeyEvent.KEYCODE_PAGE_DOWN, VK_NEXT)
        put(KeyEvent.KEYCODE_INSERT, VK_INSERT)
        put(KeyEvent.KEYCODE_SHIFT_LEFT, VK_LSHIFT)
        put(KeyEvent.KEYCODE_SHIFT_RIGHT, 0xA1)
        put(KeyEvent.KEYCODE_CTRL_LEFT, VK_LCONTROL)
        put(KeyEvent.KEYCODE_CTRL_RIGHT, 0xA3)
        put(KeyEvent.KEYCODE_ALT_LEFT, VK_LMENU)
        put(KeyEvent.KEYCODE_ALT_RIGHT, 0xA5)
        put(KeyEvent.KEYCODE_META_LEFT, VK_LWIN)
        put(KeyEvent.KEYCODE_META_RIGHT, 0x5C)
        put(KeyEvent.KEYCODE_CAPS_LOCK, 0x14)
        put(KeyEvent.KEYCODE_NUM_LOCK, 0x90)
        put(KeyEvent.KEYCODE_SCROLL_LOCK, 0x91)
        put(KeyEvent.KEYCODE_SYSRQ, VK_SNAPSHOT)
        put(KeyEvent.KEYCODE_BREAK, 0x13)
        put(KeyEvent.KEYCODE_MENU, 0x5D)
        put(KeyEvent.KEYCODE_MINUS, 0xBD)
        put(KeyEvent.KEYCODE_EQUALS, 0xBB)
        put(KeyEvent.KEYCODE_LEFT_BRACKET, 0xDB)
        put(KeyEvent.KEYCODE_RIGHT_BRACKET, 0xDD)
        put(KeyEvent.KEYCODE_BACKSLASH, 0xDC)
        put(KeyEvent.KEYCODE_SEMICOLON, 0xBA)
        put(KeyEvent.KEYCODE_APOSTROPHE, 0xDE)
        put(KeyEvent.KEYCODE_GRAVE, 0xC0)
        put(KeyEvent.KEYCODE_COMMA, 0xBC)
        put(KeyEvent.KEYCODE_PERIOD, 0xBE)
        put(KeyEvent.KEYCODE_SLASH, 0xBF)
        put(KeyEvent.KEYCODE_NUMPAD_ADD, 0x6B)
        put(KeyEvent.KEYCODE_NUMPAD_SUBTRACT, 0x6D)
        put(KeyEvent.KEYCODE_NUMPAD_MULTIPLY, 0x6A)
        put(KeyEvent.KEYCODE_NUMPAD_DIVIDE, 0x6F)
        put(KeyEvent.KEYCODE_NUMPAD_DOT, 0x6E)
    }

    fun toVk(keyCode: Int): Int? = map[keyCode]

    /** VK для символа, если он однозначно соответствует клавише (нужно для сочетаний вроде Ctrl+C). */
    fun charToVk(c: Char): Int? = when (c.lowercaseChar()) {
        in 'a'..'z' -> 0x41 + (c.lowercaseChar() - 'a')
        in '0'..'9' -> 0x30 + (c - '0')
        // кириллица по раскладке ЙЦУКЕН → та же физическая клавиша
        in 'а'..'я', 'ё' -> cyrillicToVk(c.lowercaseChar())
        ' ' -> VK_SPACE
        else -> null
    }

    private const val RU = "йцукенгшщзфывапролдячсмить"
    private const val EN = "qwertyuiopasdfghjklzxcvbnm"

    private fun cyrillicToVk(c: Char): Int? {
        val i = RU.indexOf(c)
        return if (i >= 0) 0x41 + (EN[i] - 'a') else null
    }
}
