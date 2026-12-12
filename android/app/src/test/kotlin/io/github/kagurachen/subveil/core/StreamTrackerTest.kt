package io.github.kagurachen.subveil.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class StreamTrackerTest {

    private fun blankRgba(w: Int, h: Int): ByteArray = ByteArray(w * h * 4)

    @Test
    fun confirmsHighConfidenceZhAndProtectsForeignSubtitle() {
        val w = 1280
        val h = 252
        val stride = w * 4
        val rgba = blankRgba(w, h)
        val tracker = StreamTracker()

        val dets = listOf(
            Detection(400f, 150f, 880f, 198f, 0.88f, Detection.CLS_ZH_SUB),
            Detection(410f, 196f, 870f, 236f, 0.85f, Detection.CLS_OTHER_SUB),
        )

        val boxes = tracker.update(dets, rgba, w, h, stride, tsSec = 0.0)
        assertEquals(1, boxes.size)
        val zh = boxes[0]
        // Must strictly stop at least foreignMarginPx above foreign y1 (196 - 3 = 193)
        assertTrue("Expected zh.y2 <= 193.5 but got ${zh.y2}", zh.y2 <= 193.5f)
    }

    @Test
    fun expandsSmoothlyOnProgressiveSubtitleGrowth() {
        val w = 1280
        val h = 280
        val stride = w * 4
        val rgba = blankRgba(w, h)
        val tracker = StreamTracker()

        val b1 = tracker.update(
            listOf(Detection(160f, 200f, 240f, 235f, 0.82f, Detection.CLS_ZH_SUB)),
            rgba, w, h, stride, tsSec = 0.0,
        )
        assertEquals(1, b1.size)

        val b2 = tracker.update(
            listOf(Detection(160f, 200f, 360f, 235f, 0.85f, Detection.CLS_ZH_SUB)),
            rgba, w, h, stride, tsSec = 0.2,
        )
        assertEquals(1, b2.size)
        // Right edge should snap forward + apply bounded lookahead
        assertTrue("Expected x2 >= 360 but got ${b2[0].x2}", b2[0].x2 >= 360f)
    }

    @Test
    fun suppressesSingleFrameLowConfGlitch() {
        val w = 1280
        val h = 252
        val stride = w * 4
        val rgba = blankRgba(w, h)
        val tracker = StreamTracker()

        val b1 = tracker.update(
            listOf(Detection(100f, 120f, 200f, 150f, 0.45f, Detection.CLS_ZH_SUB)),
            rgba, w, h, stride, tsSec = 0.0,
        )
        assertEquals("Single-frame tentative glitch should not emit immediately", 0, b1.size)
    }
}
