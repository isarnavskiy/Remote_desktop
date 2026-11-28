package com.remotedesk.client

import com.remotedesk.client.net.Crypto
import org.junit.Assert.assertEquals
import org.junit.Test

/** Тестовые векторы общие с хостом (host/RemoteDesk.Host/SelfTest.cs) — гарантия совместимости. */
class CryptoTest {
    @Test
    fun pbkdf2MatchesReference() {
        val key = Crypto.pbkdf2("correct horse battery", ByteArray(16) { it.toByte() }, 1000)
        assertEquals("02169E674D80C0FC7292E8610C8F17BE140DF062AF9AA33EA85EAABECFFDF08D", Crypto.hex(key))
    }

    @Test
    fun authProofMatchesReference() {
        val key = Crypto.pbkdf2("correct horse battery", ByteArray(16) { it.toByte() }, 1000)
        val proof = Crypto.authProof(key, ByteArray(32) { 0x11 }, ByteArray(32) { 0x22 })
        assertEquals("893AAFE171710245BC8B167A864656575A31D90941046352905E2078C383124C", Crypto.hex(proof))
    }

    @Test
    fun fingerprintFormat() {
        val fp = Crypto.formatFingerprint(ByteArray(32) { 0xAB.toByte() })
        assertEquals("ABAB ABAB ABAB ABAB ABAB ABAB ABAB ABAB", fp)
    }
}
