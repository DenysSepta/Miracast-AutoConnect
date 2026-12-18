package io.github.denyssepta.miracastautoconnect

import org.junit.Assert.*
import org.junit.Test

class TriggerTest {
    @Test fun windowsVector() {
        val key = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f"
        val packet = Trigger.packet(key, 1800000000L, ByteArray(16) { it.toByte() })
        assertEquals("MAC1|1800000000|000102030405060708090a0b0c0d0e0f|" +
            "5b4bb6a2df28d89765276d11fd0f7f5193396b2f5614540dcd128813e119ae8c",
            String(packet, Charsets.US_ASCII))
        assertFalse(Trigger.packet(key).contentEquals(Trigger.packet(key)))
        assertTrue(runCatching { Trigger.packet("") }.isFailure)
    }
}
