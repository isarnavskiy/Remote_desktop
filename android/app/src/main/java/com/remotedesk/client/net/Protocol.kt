package com.remotedesk.client.net

/** Типы сообщений. Описание: docs/PROTOCOL.md. Должны совпадать с host/.../Net/Wire.cs. */
object Msg {
    const val PROTOCOL_VERSION = 1

    const val CLIENT_HELLO = 0x01
    const val SERVER_CHALLENGE = 0x02
    const val CLIENT_AUTH = 0x03
    const val AUTH_RESULT = 0x04

    const val VIDEO_CONFIG = 0x10
    const val VIDEO_FRAME = 0x11

    const val MOUSE_MOVE = 0x20
    const val MOUSE_BUTTON = 0x21
    const val MOUSE_WHEEL = 0x22
    const val KEY = 0x23
    const val TEXT = 0x24

    const val CLIPBOARD = 0x30

    const val SET_MONITOR = 0x40
    const val SET_QUALITY = 0x41
    const val REQUEST_KEYFRAME = 0x42

    const val PING = 0x50
    const val PONG = 0x51

    const val MONITORS = 0x60
    const val STATUS = 0x61

    const val BYE = 0x7F

    const val MAX_PAYLOAD = 16 * 1024 * 1024
}

/** Пресеты качества. maxWidth применяется при программном кодировании (x264) на ПК. */
enum class Quality(val title: String, val maxWidth: Int, val fps: Int, val bitrateKbps: Int) {
    MAX("Максимум: 60 к/с, 20 Мбит/с", 3840, 60, 20_000),
    BALANCED("Баланс: 60 к/с, 10 Мбит/с", 1920, 60, 10_000),
    MOBILE("Мобильная сеть: 30 к/с, 3 Мбит/с", 1280, 30, 3_000),
    SAVER("Экономия: 20 к/с, 1,5 Мбит/с", 1280, 20, 1_500),
}

data class MonitorItem(val index: Int, val name: String, val width: Int, val height: Int, val primary: Boolean)
