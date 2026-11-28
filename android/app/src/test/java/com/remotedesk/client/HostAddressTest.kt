package com.remotedesk.client

import com.remotedesk.client.net.HostAddress
import org.junit.Assert.assertEquals
import org.junit.Test

class HostAddressTest {
    @Test
    fun parsesAllForms() {
        assertEquals("192.168.1.16" to 47800, HostAddress.split("192.168.1.16", 47800))
        assertEquals("203.0.113.5" to 47801, HostAddress.split("203.0.113.5:47801", 47800))
        assertEquals("2001:db8::5" to 47800, HostAddress.split("2001:db8::5", 47800))
        assertEquals("2001:db8::5" to 47802, HostAddress.split("[2001:db8::5]:47802", 47800))
        assertEquals("pc.example.org" to 47800, HostAddress.split("pc.example.org", 47800))
        assertEquals("203.0.113.5", HostAddress.host("203.0.113.5:47801"))
    }
}
