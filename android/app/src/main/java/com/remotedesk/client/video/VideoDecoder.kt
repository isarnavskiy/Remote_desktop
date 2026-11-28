package com.remotedesk.client.video

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer

/**
 * Аппаратный декодер H.264 (MediaCodec) в асинхронном режиме.
 * Все обращения к кодеку идут через один HandlerThread — без гонок.
 * Кадр выводится на Surface сразу, без очереди воспроизведения: нам важна задержка, а не плавность.
 */
class VideoDecoder(
    private val surface: Surface,
    private val onVideoSize: (Int, Int) -> Unit,
    private val onNeedKeyframe: () -> Unit,
) {
    private class Pending(val data: ByteArray, val offset: Int, val length: Int, val ptsUs: Long, val key: Boolean)

    private val thread = HandlerThread("rd-decoder").apply { start() }
    private val handler = Handler(thread.looper)
    private var codec: MediaCodec? = null
    private val freeInputs = ArrayDeque<Int>()
    private val pending = ArrayDeque<Pending>()
    private var waitForKey = true

    @Volatile var framesRendered = 0L
        private set

    fun configure(width: Int, height: Int, sps: ByteArray, pps: ByteArray) = handler.post {
        releaseCodec()
        pending.clear()
        freeInputs.clear()
        waitForKey = true
        try {
            val mime = MediaFormat.MIMETYPE_VIDEO_AVC
            val c = MediaCodec.createDecoderByType(mime)
            val format = MediaFormat.createVideoFormat(mime, width.coerceAtLeast(64), height.coerceAtLeast(64))
            format.setByteBuffer("csd-0", ByteBuffer.wrap(START_CODE + sps))
            format.setByteBuffer("csd-1", ByteBuffer.wrap(START_CODE + pps))
            format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, (width * height).coerceAtLeast(1 shl 20))
            format.setInteger(MediaFormat.KEY_PRIORITY, 0) // реальное время
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val caps = c.codecInfo.getCapabilitiesForType(mime)
                if (caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency)) {
                    format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                }
            }
            // Режимы низкой задержки производителей (Snapdragon / Exynos в Galaxy S26).
            val name = c.name.lowercase()
            if ("qti" in name || "qcom" in name) format.setInteger("vendor.qti-ext-dec-low-latency.enable", 1)
            if ("exynos" in name) format.setInteger("vendor.rtc-ext-dec-low-latency.enable", 1)

            c.setCallback(object : MediaCodec.Callback() {
                override fun onInputBufferAvailable(mc: MediaCodec, index: Int) {
                    if (mc !== codec) return
                    freeInputs.addLast(index)
                    feed()
                }

                override fun onOutputBufferAvailable(mc: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
                    if (mc !== codec) return
                    try {
                        mc.releaseOutputBuffer(index, true)
                        framesRendered++
                    } catch (e: IllegalStateException) {
                        Log.w(TAG, "release output", e)
                    }
                }

                override fun onOutputFormatChanged(mc: MediaCodec, f: MediaFormat) {
                    var w = f.getInteger(MediaFormat.KEY_WIDTH)
                    var h = f.getInteger(MediaFormat.KEY_HEIGHT)
                    if (f.containsKey("crop-right") && f.containsKey("crop-left")) {
                        w = f.getInteger("crop-right") - f.getInteger("crop-left") + 1
                    }
                    if (f.containsKey("crop-bottom") && f.containsKey("crop-top")) {
                        h = f.getInteger("crop-bottom") - f.getInteger("crop-top") + 1
                    }
                    onVideoSize(w, h)
                }

                override fun onError(mc: MediaCodec, e: MediaCodec.CodecException) {
                    Log.e(TAG, "decoder error", e)
                    if (mc === codec) onNeedKeyframe()
                }
            }, handler)
            c.configure(format, surface, null, 0)
            c.start()
            codec = c
            onVideoSize(width, height)
        } catch (e: Exception) {
            Log.e(TAG, "decoder configure failed", e)
            releaseCodec()
        }
    }

    fun submit(data: ByteArray, offset: Int, length: Int, keyFrame: Boolean, ptsUs: Long) = handler.post {
        if (codec == null) return@post
        if (waitForKey) {
            if (!keyFrame) return@post
            waitForKey = false
        }
        if (pending.size > 30) {
            // Декодер не успевает — сбрасываем очередь и ждём ключевой кадр.
            pending.clear()
            waitForKey = true
            onNeedKeyframe()
            return@post
        }
        pending.addLast(Pending(data, offset, length, ptsUs, keyFrame))
        feed()
    }

    private fun feed() {
        val c = codec ?: return
        while (freeInputs.isNotEmpty() && pending.isNotEmpty()) {
            val index = freeInputs.removeFirst()
            val p = pending.removeFirst()
            try {
                val buf = c.getInputBuffer(index) ?: continue
                if (p.length > buf.capacity()) {
                    Log.w(TAG, "frame too big: ${p.length} > ${buf.capacity()}")
                    freeInputs.addFirst(index)
                    waitForKey = true
                    onNeedKeyframe()
                    continue
                }
                buf.clear()
                buf.put(p.data, p.offset, p.length)
                c.queueInputBuffer(index, 0, p.length, p.ptsUs, 0)
            } catch (e: IllegalStateException) {
                Log.w(TAG, "queue input", e)
                return
            }
        }
    }

    private fun releaseCodec() {
        val c = codec ?: return
        codec = null
        try { c.stop() } catch (_: Exception) {}
        try { c.release() } catch (_: Exception) {}
    }

    fun release() {
        handler.post {
            releaseCodec()
            thread.quitSafely()
        }
    }

    companion object {
        private const val TAG = "RemoteDesk"
        private val START_CODE = byteArrayOf(0, 0, 0, 1)
    }
}
