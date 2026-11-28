package com.remotedesk.client.input

import android.graphics.Matrix
import android.graphics.PointF
import android.graphics.RectF
import android.os.Handler
import android.os.Looper
import android.view.InputDevice
import android.view.MotionEvent
import android.view.ViewConfiguration
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min

/** Геометрия: где на экране телефона находится картинка ПК (с учётом масштаба и сдвига). */
class Viewport {
    var viewW = 1f
    var viewH = 1f
    var videoW = 16
    var videoH = 9
    var zoom = 1f
    var panX = 0f
    var panY = 0f

    fun contentRect(): RectF {
        val s = min(viewW / videoW, viewH / videoH) * zoom
        val cw = videoW * s
        val ch = videoH * s
        val l = (viewW - cw) / 2 + panX
        val t = (viewH - ch) / 2 + panY
        return RectF(l, t, l + cw, t + ch)
    }

    fun clampPan() {
        val s = min(viewW / videoW, viewH / videoH) * zoom
        val maxX = max(0f, (videoW * s - viewW) / 2)
        val maxY = max(0f, (videoH * s - viewH) / 2)
        panX = panX.coerceIn(-maxX, maxX)
        panY = panY.coerceIn(-maxY, maxY)
    }

    fun toNormalized(x: Float, y: Float): PointF {
        val r = contentRect()
        return PointF(((x - r.left) / r.width()).coerceIn(0f, 1f), ((y - r.top) / r.height()).coerceIn(0f, 1f))
    }

    fun toView(nx: Float, ny: Float): PointF {
        val r = contentRect()
        return PointF(r.left + nx * r.width(), r.top + ny * r.height())
    }

    /** Матрица для TextureView: растянутое на весь View изображение → нужный прямоугольник. */
    fun matrix(): Matrix {
        val r = contentRect()
        return Matrix().apply {
            setScale(r.width() / viewW, r.height() / viewH)
            postTranslate(r.left, r.top)
        }
    }
}

interface PointerSink {
    fun moveTo(nx: Float, ny: Float)
    fun button(button: Int, down: Boolean)
    fun wheel(dy: Int, dx: Int)
    fun toggleKeyboard()
    fun viewportChanged()
}

/**
 * Жесты.
 *
 * Режим «Тачпад» (по умолчанию, как на ноутбуке):
 *   • ведение одним пальцем — двигает курсор (с ускорением);
 *   • касание — левый клик, двойное касание — двойной клик;
 *   • касание-и-ведение (второе касание сразу после первого) — перетаскивание;
 *   • долгое нажатие — правый клик;
 *   • касание двумя пальцами — правый клик;
 *   • ведение двумя пальцами — прокрутка (вертикальная и горизонтальная);
 *   • щипок — масштаб картинки на телефоне (на ПК ничего не меняется);
 *   • касание тремя пальцами — клавиатура.
 *
 * Режим «Прямое касание»: курсор прыгает под палец, касание — клик в этой точке,
 * ведение — перетаскивание, долгое нажатие — правый клик. Двух- и трёхпальцевые жесты те же.
 */
class TouchController(touchSlop: Int, private val vp: Viewport, private val sink: PointerSink) {
    var trackpadMode = true
    var sensitivity = 1.0f

    var cursorX = 0.5f
        private set
    var cursorY = 0.5f
        private set

    private enum class Two { NONE, UNDECIDED, SCROLL, PINCH }

    private val slop = touchSlop.toFloat()
    private val handler = Handler(Looper.getMainLooper())
    private val longPressMs = ViewConfiguration.getLongPressTimeout().toLong()

    private var downTime = 0L
    private var downX = 0f
    private var downY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var lastMoveTime = 0L
    private var maxPointers = 0
    private var moved = false
    private var dragging = false
    private var tapDragArmed = false
    private var longPressFired = false
    private var lastTapUpTime = 0L
    private var lastTapX = 0f
    private var lastTapY = 0f

    private var two = Two.NONE
    private var pinchStartDist = 1f
    private var pinchStartZoom = 1f
    private var focusStartX = 0f
    private var focusStartY = 0f
    private var lastFocusX = 0f
    private var lastFocusY = 0f
    private var scrollAccX = 0f
    private var scrollAccY = 0f

    private val longPress = Runnable {
        if (maxPointers == 1 && !moved) {
            longPressFired = true
            if (!trackpadMode) moveCursorTo(downX, downY)
            click(1)
        }
    }

    fun onTouchEvent(e: MotionEvent): Boolean {
        if (e.isFromSource(InputDevice.SOURCE_MOUSE)) return onMouseEvent(e)

        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                maxPointers = 1
                downTime = e.eventTime
                downX = e.x; downY = e.y
                lastX = e.x; lastY = e.y
                lastMoveTime = e.eventTime
                moved = false
                longPressFired = false
                two = Two.NONE
                tapDragArmed = trackpadMode && e.eventTime - lastTapUpTime < 300 &&
                    hypot(e.x - lastTapX, e.y - lastTapY) < slop * 4
                if (!trackpadMode) moveCursorTo(e.x, e.y)
                handler.postDelayed(longPress, longPressMs)
            }

            MotionEvent.ACTION_POINTER_DOWN -> {
                maxPointers = max(maxPointers, e.pointerCount)
                handler.removeCallbacks(longPress)
                if (e.pointerCount == 2 && !dragging) {
                    two = Two.UNDECIDED
                    pinchStartDist = max(spacing(e), 1f)
                    pinchStartZoom = vp.zoom
                    focusStartX = focusX(e); focusStartY = focusY(e)
                    lastFocusX = focusStartX; lastFocusY = focusStartY
                    scrollAccX = 0f; scrollAccY = 0f
                } else if (e.pointerCount > 2) {
                    two = Two.NONE
                }
            }

            MotionEvent.ACTION_MOVE -> {
                if (e.pointerCount == 1 && maxPointers == 1) {
                    val dx = e.x - lastX
                    val dy = e.y - lastY
                    if (!moved && hypot(e.x - downX, e.y - downY) > slop) {
                        moved = true
                        handler.removeCallbacks(longPress)
                        if (!trackpadMode || tapDragArmed) {
                            sink.button(0, true)
                            dragging = true
                        }
                    }
                    if (moved) {
                        if (trackpadMode) moveCursorRelative(dx, dy, e.eventTime - lastMoveTime)
                        else moveCursorTo(e.x, e.y)
                    }
                    lastX = e.x; lastY = e.y
                    lastMoveTime = e.eventTime
                } else if (e.pointerCount == 2 && two != Two.NONE) {
                    handleTwoFingers(e)
                }
            }

            MotionEvent.ACTION_POINTER_UP -> {
                // Оставшийся палец не должен «прыгнуть» курсором.
                val remaining = if (e.actionIndex == 0) 1 else 0
                if (remaining < e.pointerCount) {
                    lastX = e.getX(remaining); lastY = e.getY(remaining)
                }
            }

            MotionEvent.ACTION_UP -> {
                handler.removeCallbacks(longPress)
                val duration = e.eventTime - downTime
                if (dragging) {
                    sink.button(0, false)
                    dragging = false
                } else if (!longPressFired) {
                    when (maxPointers) {
                        1 -> if (!moved && duration < 350) {
                            if (!trackpadMode) moveCursorTo(e.x, e.y)
                            click(0)
                            lastTapUpTime = e.eventTime
                            lastTapX = e.x; lastTapY = e.y
                        }
                        2 -> if (two == Two.UNDECIDED && duration < 350) click(1)
                        3 -> if (duration < 500) sink.toggleKeyboard()
                    }
                }
                two = Two.NONE
                tapDragArmed = false
            }

            MotionEvent.ACTION_CANCEL -> {
                handler.removeCallbacks(longPress)
                if (dragging) sink.button(0, false)
                dragging = false
                two = Two.NONE
            }
        }
        return true
    }

    private fun handleTwoFingers(e: MotionEvent) {
        val fx = focusX(e)
        val fy = focusY(e)
        val dist = spacing(e)
        if (two == Two.UNDECIDED) {
            if (abs(dist - pinchStartDist) > slop * 2) two = Two.PINCH
            else if (hypot(fx - focusStartX, fy - focusStartY) > slop) two = Two.SCROLL
        }
        when (two) {
            Two.PINCH -> {
                vp.zoom = (pinchStartZoom * dist / pinchStartDist).coerceIn(1f, 6f)
                vp.panX += fx - lastFocusX
                vp.panY += fy - lastFocusY
                vp.clampPan()
                sink.viewportChanged()
            }
            Two.SCROLL -> {
                // «Естественная» прокрутка: палец вверх — содержимое вверх. 120 = один щелчок колеса ≈ 40 px.
                scrollAccY += (fy - lastFocusY) * 3f
                scrollAccX += -(fx - lastFocusX) * 3f
                val sy = scrollAccY.toInt()
                val sx = scrollAccX.toInt()
                if (sy != 0 || sx != 0) {
                    sink.wheel(sy, sx)
                    scrollAccY -= sy
                    scrollAccX -= sx
                }
            }
            else -> {}
        }
        lastFocusX = fx
        lastFocusY = fy
    }

    /** Физическая мышь (Bluetooth, USB-C, DeX). */
    fun onMouseEvent(e: MotionEvent): Boolean {
        when (e.actionMasked) {
            MotionEvent.ACTION_HOVER_MOVE, MotionEvent.ACTION_MOVE -> moveCursorTo(e.x, e.y)
            MotionEvent.ACTION_BUTTON_PRESS -> mouseButton(e.actionButton)?.let { moveCursorTo(e.x, e.y); sink.button(it, true) }
            MotionEvent.ACTION_BUTTON_RELEASE -> mouseButton(e.actionButton)?.let { sink.button(it, false) }
            MotionEvent.ACTION_SCROLL -> {
                val v = e.getAxisValue(MotionEvent.AXIS_VSCROLL)
                val h = e.getAxisValue(MotionEvent.AXIS_HSCROLL)
                sink.wheel((v * 120).toInt(), (h * 120).toInt())
            }
        }
        return true
    }

    private fun mouseButton(b: Int): Int? = when (b) {
        MotionEvent.BUTTON_PRIMARY -> 0
        MotionEvent.BUTTON_SECONDARY -> 1
        MotionEvent.BUTTON_TERTIARY -> 2
        MotionEvent.BUTTON_BACK -> 3
        MotionEvent.BUTTON_FORWARD -> 4
        else -> null
    }

    fun click(button: Int) {
        sink.button(button, true)
        sink.button(button, false)
    }

    private fun moveCursorTo(x: Float, y: Float) {
        val p = vp.toNormalized(x, y)
        cursorX = p.x; cursorY = p.y
        sink.moveTo(cursorX, cursorY)
    }

    private fun moveCursorRelative(dx: Float, dy: Float, dtMs: Long) {
        val r = vp.contentRect()
        val speed = hypot(dx, dy) / max(dtMs, 1L) // px/мс
        val gain = sensitivity * (1f + min(speed, 3f) * 0.6f)
        cursorX = (cursorX + dx * gain / r.width()).coerceIn(0f, 1f)
        cursorY = (cursorY + dy * gain / r.height()).coerceIn(0f, 1f)
        sink.moveTo(cursorX, cursorY)
        keepCursorVisible()
    }

    /** При увеличении сдвигаем картинку, чтобы курсор не уходил за край экрана. */
    private fun keepCursorVisible() {
        if (vp.zoom <= 1f) return
        val p = vp.toView(cursorX, cursorY)
        val margin = min(vp.viewW, vp.viewH) * 0.12f
        var changed = false
        if (p.x < margin) { vp.panX += margin - p.x; changed = true }
        if (p.x > vp.viewW - margin) { vp.panX -= p.x - (vp.viewW - margin); changed = true }
        if (p.y < margin) { vp.panY += margin - p.y; changed = true }
        if (p.y > vp.viewH - margin) { vp.panY -= p.y - (vp.viewH - margin); changed = true }
        if (changed) { vp.clampPan(); sink.viewportChanged() }
    }

    fun resetZoom() {
        vp.zoom = 1f; vp.panX = 0f; vp.panY = 0f
        sink.viewportChanged()
    }

    private fun spacing(e: MotionEvent) = hypot(e.getX(0) - e.getX(1), e.getY(0) - e.getY(1))
    private fun focusX(e: MotionEvent) = (e.getX(0) + e.getX(1)) / 2
    private fun focusY(e: MotionEvent) = (e.getY(0) + e.getY(1)) / 2
}
