package io.github.denyssepta.miracastautoconnect

import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

internal object Trigger {
    val keyPattern = Regex("[0-9a-f]{64}")
    private val random = SecureRandom()
    private fun ByteArray.hex() = joinToString("") { (it.toInt() and 255).toString(16).padStart(2, '0') }

    fun packet(keyHex: String, seconds: Long = System.currentTimeMillis() / 1000,
               nonce: ByteArray = ByteArray(16).also(random::nextBytes)): ByteArray {
        require(keyPattern.matches(keyHex) && nonce.size == 16)
        val mac = Mac.getInstance("HmacSHA256")
        val key = keyHex.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        val body = "MAC1|$seconds|${nonce.hex()}"
        val tag = mac.doFinal(body.toByteArray(Charsets.US_ASCII))
        return "$body|${tag.hex()}".toByteArray(Charsets.US_ASCII)
    }
}
