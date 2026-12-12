package io.github.kagurachen.subveil.core

import ai.onnxruntime.OnnxTensor
import ai.onnxruntime.OrtEnvironment
import ai.onnxruntime.OrtSession
import ai.onnxruntime.TensorInfo
import android.content.Context
import java.io.Closeable
import java.io.File
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer
import kotlin.math.floor
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

data class Detection(
    val x1: Float,
    val y1: Float,
    val x2: Float,
    val y2: Float,
    val conf: Float,
    val classId: Int,
) {
    val width: Float get() = max(0f, x2 - x1)
    val height: Float get() = max(0f, y2 - y1)
    val cx: Float get() = 0.5f * (x1 + x2)
    val cy: Float get() = 0.5f * (y1 + y2)

    companion object {
        const val CLS_ZH_SUB = 0
        const val CLS_OTHER_SUB = 1
    }
}

/**
 * High-speed ONNX Runtime YOLO11n subtitle detector for Android.
 * Uses in-process XNNPACK (ARM NEON SIMD) acceleration with dry-run verification and clean CPU fallback.
 * Avoids vendor NNAPI HAL drivers which frequently abort natively on YOLO11n Resize/SiLU subgraphs.
 */
class SubtitleDetector(
    context: Context,
    customModelPath: String = "",
    useHardwareAccel: Boolean = true,
) : Closeable {

    private val env: OrtEnvironment = OrtEnvironment.getEnvironment()
    private val session: OrtSession
    private val inputName: String
    val inputH: Int
    val inputW: Int
    val providerLabel: String
    val modelDisplayName: String

    private val inputArray: FloatArray
    private val inputBuffer: FloatBuffer
    private val inputShape: LongArray
    private var outputScratch: FloatArray = FloatArray(0)

    init {
        val modelFile = resolveModelFile(context, customModelPath)
        modelDisplayName = modelFile.name

        val (createdSession, label) = createBestSession(modelFile.absolutePath, useHardwareAccel)
        session = createdSession
        providerLabel = label

        val firstInput = session.inputInfo.entries.first()
        inputName = firstInput.key
        val tensorInfo = firstInput.value.info as? TensorInfo
        val shape = tensorInfo?.shape
        inputH = if (shape != null && shape.size == 4 && shape[2] > 0) shape[2].toInt() else 256
        inputW = if (shape != null && shape.size == 4 && shape[3] > 0) shape[3].toInt() else 960

        inputShape = longArrayOf(1L, 3L, inputH.toLong(), inputW.toLong())
        inputArray = FloatArray(3 * inputH * inputW)
        inputBuffer = ByteBuffer
            .allocateDirect(inputArray.size * 4)
            .order(ByteOrder.nativeOrder())
            .asFloatBuffer()
    }

    private fun createBestSession(modelPath: String, useHardwareAccel: Boolean): Pair<OrtSession, String> {
        val threads = (Runtime.getRuntime().availableProcessors() / 2).coerceIn(2, 4)

        // XNNPACK provides fast ARM NEON SIMD acceleration completely in-process without OEM NNAPI HAL crashes.
        if (useHardwareAccel) {
            try {
                val opts = OrtSession.SessionOptions()
                try {
                    opts.setOptimizationLevel(OrtSession.SessionOptions.OptLevel.ALL_OPT)
                    opts.setIntraOpNumThreads(threads)
                    opts.addXnnpack(mapOf("intra_op_num_threads" to threads.toString()))
                    val s = env.createSession(modelPath, opts)
                    if (verifyDryRun(s)) {
                        return s to "XNNPACK"
                    } else {
                        s.close()
                    }
                } finally {
                    opts.close()
                }
            } catch (_: Throwable) {
                // Fall through to standard multi-thread CPU
            }
        }

        val cpuOpts = OrtSession.SessionOptions()
        return try {
            cpuOpts.setOptimizationLevel(OrtSession.SessionOptions.OptLevel.ALL_OPT)
            cpuOpts.setIntraOpNumThreads(threads)
            env.createSession(modelPath, cpuOpts) to "CPU"
        } finally {
            cpuOpts.close()
        }
    }

    private fun verifyDryRun(sess: OrtSession): Boolean {
        return try {
            val first = sess.inputInfo.entries.first()
            val info = first.value.info as? TensorInfo
            val shape = info?.shape
            val h = if (shape != null && shape.size == 4 && shape[2] > 0) shape[2] else 256L
            val w = if (shape != null && shape.size == 4 && shape[3] > 0) shape[3] else 960L
            val count = (3 * h * w).toInt()
            val dummy = ByteBuffer.allocateDirect(count * 4).order(ByteOrder.nativeOrder()).asFloatBuffer()
            OnnxTensor.createTensor(env, dummy, longArrayOf(1L, 3L, h, w)).use { tensor ->
                sess.run(mapOf(first.key to tensor)).use { results ->
                    results.size() > 0
                }
            }
        } catch (_: Throwable) {
            false
        }
    }

    /**
     * Detect subtitles directly from a bottom-ROI RGBA_8888 pixel array.
     */
    fun detectRgba(
        rgba: ByteArray,
        roiW: Int,
        roiH: Int,
        rowStride: Int,
        confThresh: Float = 0.25f,
        iouThresh: Float = 0.45f,
    ): List<Detection> {
        if (roiW <= 0 || roiH <= 0) return emptyList()

        val prep = preprocessLetterboxRgba(rgba, roiW, roiH, rowStride)
        inputBuffer.rewind()
        inputBuffer.put(inputArray)
        inputBuffer.rewind()

        val candidates = ArrayList<Detection>(24)
        OnnxTensor.createTensor(env, inputBuffer, inputShape).use { tensor ->
            session.run(mapOf(inputName to tensor)).use { results ->
                val outTensor = results[0] as OnnxTensor
                val dims = outTensor.info.shape // [1, 4 + nc, N]
                if (dims.size != 3 || dims[1] < 5) return emptyList()

                val channels = dims[1].toInt()
                val numAnchors = dims[2].toInt()
                val numClasses = channels - 4
                val needed = channels * numAnchors
                if (outputScratch.size != needed) {
                    outputScratch = FloatArray(needed)
                }
                val raw = outputScratch
                val fb = outTensor.floatBuffer
                fb.rewind()
                fb.get(raw)

                val invRatio = 1.0f / prep.ratio
                val padX = prep.padLeft.toFloat()
                val padY = prep.padTop.toFloat()
                val fW = roiW.toFloat()
                val fH = roiH.toFloat()

                for (a in 0 until numAnchors) {
                    var bestCls = 0
                    var bestScore = raw[4 * numAnchors + a]
                    for (c in 1 until numClasses) {
                        val sc = raw[(4 + c) * numAnchors + a]
                        if (sc > bestScore) {
                            bestScore = sc
                            bestCls = c
                        }
                    }
                    if (bestScore < confThresh) continue

                    val cx = raw[a]
                    val cy = raw[numAnchors + a]
                    val bw = raw[2 * numAnchors + a]
                    val bh = raw[3 * numAnchors + a]

                    val x1 = ((cx - 0.5f * bw - padX) * invRatio).coerceIn(0f, fW)
                    val y1 = ((cy - 0.5f * bh - padY) * invRatio).coerceIn(0f, fH)
                    val x2 = ((cx + 0.5f * bw - padX) * invRatio).coerceIn(0f, fW)
                    val y2 = ((cy + 0.5f * bh - padY) * invRatio).coerceIn(0f, fH)

                    if (x2 - x1 < 4f || y2 - y1 < 4f) continue
                    candidates.add(Detection(x1, y1, x2, y2, bestScore, bestCls))
                }
            }
        }

        if (candidates.size <= 1) return candidates
        return agnosticNms(candidates, iouThresh)
    }

    private data class LetterboxMeta(val ratio: Float, val padLeft: Int, val padTop: Int)

    private fun preprocessLetterboxRgba(
        rgba: ByteArray,
        srcW: Int,
        srcH: Int,
        rowStride: Int,
    ): LetterboxMeta {
        val ratio = min(inputH.toFloat() / srcH, inputW.toFloat() / srcW)
        val newW = (srcW * ratio).roundToInt().coerceIn(1, inputW)
        val newH = (srcH * ratio).roundToInt().coerceIn(1, inputH)
        val padLeft = (inputW - newW) / 2
        val padTop = (inputH - newH) / 2

        val padVal = 114f / 255f
        val planeSize = inputH * inputW
        inputArray.fill(padVal)

        val scaleX = srcW.toFloat() / newW
        val scaleY = srcH.toFloat() / newH
        val inv255 = 1f / 255f
        val maxX = srcW - 1
        val maxY = srcH - 1
        val maxOffset = rgba.size - 3

        val gBase = planeSize
        val bBase = 2 * planeSize

        for (dy in 0 until newH) {
            val sy = (dy + 0.5f) * scaleY - 0.5f
            val y0 = floor(sy).toInt().coerceIn(0, maxY)
            val y1 = min(y0 + 1, maxY)
            val wy = (sy - y0).coerceIn(0f, 1f)
            val wy0 = 1f - wy

            val row0 = y0 * rowStride
            val row1 = y1 * rowStride
            val dstRowOff = (padTop + dy) * inputW + padLeft

            for (dx in 0 until newW) {
                val sx = (dx + 0.5f) * scaleX - 0.5f
                val x0 = floor(sx).toInt().coerceIn(0, maxX)
                val x1 = min(x0 + 1, maxX)
                val wx = (sx - x0).coerceIn(0f, 1f)
                val wx0 = 1f - wx

                val w00 = wx0 * wy0
                val w10 = wx * wy0
                val w01 = wx0 * wy
                val w11 = wx * wy

                val p00 = row0 + (x0 shl 2)
                val p10 = row0 + (x1 shl 2)
                val p01 = row1 + (x0 shl 2)
                val p11 = row1 + (x1 shl 2)
                if (p11 >= maxOffset) continue

                val r = ((rgba[p00].toInt() and 0xFF) * w00 +
                    (rgba[p10].toInt() and 0xFF) * w10 +
                    (rgba[p01].toInt() and 0xFF) * w01 +
                    (rgba[p11].toInt() and 0xFF) * w11) * inv255
                val g = ((rgba[p00 + 1].toInt() and 0xFF) * w00 +
                    (rgba[p10 + 1].toInt() and 0xFF) * w10 +
                    (rgba[p01 + 1].toInt() and 0xFF) * w01 +
                    (rgba[p11 + 1].toInt() and 0xFF) * w11) * inv255
                val b = ((rgba[p00 + 2].toInt() and 0xFF) * w00 +
                    (rgba[p10 + 2].toInt() and 0xFF) * w10 +
                    (rgba[p01 + 2].toInt() and 0xFF) * w01 +
                    (rgba[p11 + 2].toInt() and 0xFF) * w11) * inv255

                val dIdx = dstRowOff + dx
                inputArray[dIdx] = r
                inputArray[gBase + dIdx] = g
                inputArray[bBase + dIdx] = b
            }
        }
        return LetterboxMeta(ratio, padLeft, padTop)
    }

    private fun agnosticNms(dets: ArrayList<Detection>, iouThresh: Float): List<Detection> {
        dets.sortByDescending { it.conf }
        val kept = ArrayList<Detection>(dets.size)
        val suppressed = BooleanArray(dets.size)

        for (i in dets.indices) {
            if (suppressed[i]) continue
            val a = dets[i]
            kept.add(a)
            val areaA = a.width * a.height

            for (j in (i + 1) until dets.size) {
                if (suppressed[j]) continue
                val b = dets[j]
                val ix1 = max(a.x1, b.x1)
                val iy1 = max(a.y1, b.y1)
                val ix2 = min(a.x2, b.x2)
                val iy2 = min(a.y2, b.y2)
                val inter = max(0f, ix2 - ix1) * max(0f, iy2 - iy1)
                if (inter <= 0f) continue

                val areaB = b.width * b.height
                val iou = inter / (areaA + areaB - inter + 1e-6f)
                if (iou > iouThresh) suppressed[j] = true
            }
        }
        return kept
    }

    override fun close() {
        session.close()
    }

    companion object {
        const val BUNDLED_MODEL_ASSET = "best.onnx"

        fun resolveModelFile(context: Context, customPath: String): File {
            if (customPath.isNotBlank()) {
                val custom = File(customPath)
                if (custom.exists() && custom.length() > 0L) return custom
            }
            val modelsDir = File(context.filesDir, "models").apply { mkdirs() }
            val cached = File(modelsDir, BUNDLED_MODEL_ASSET)
            if (!cached.exists() || cached.length() == 0L) {
                context.assets.open(BUNDLED_MODEL_ASSET).use { input ->
                    cached.outputStream().use { output -> input.copyTo(output) }
                }
            }
            return cached
        }
    }
}
