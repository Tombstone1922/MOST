package com.v2ray.ang.fmt

import com.google.gson.JsonObject
import com.v2ray.ang.core.CoreOutboundBuilder
import com.v2ray.ang.dto.V2rayConfig.OutboundBean.StreamSettingsBean
import org.junit.jupiter.api.Assertions.*
import org.junit.jupiter.api.Test
import java.net.URI

class VlessImportRegressionTest {
    @Test fun queryPreservesPaddingFlagsAndEmptyValues() {
        assertEquals(mapOf("pbk" to "abc==", "authority" to "", "flag" to "", "serviceName" to "abc"),
            FmtBase().getQueryParam(URI("vless://id@example.test:443?pbk=abc==&authority=&flag&serviceName=abc&")))
        assertTrue(FmtBase().getQueryParam(URI("vless://id@example.test:443")).isEmpty())
    }
    @Test fun baseVlessDoesNotNeedAQuery() {
        val p = VlessFmt.parse("vless://id@example.test:443#Name")
        assertNotNull(p);assertEquals("id", p?.password);assertEquals("tcp", p?.network)
        assertNull(VlessFmt.parse("vless://id@example.test:0"))
    }
    @Test fun realityTransportsKeepTheirOwnParameters() {
        for (type in listOf("tcp", "grpc", "xhttp")) {
            val p = VlessFmt.parse("vless://id@example.test:443?type=$type&security=reality&authority=&pbk=abc==&fp=firefox&sid=ab&sni=cover.test&serviceName=bridge&path=%2Fpath&mode=auto&flag&")!!
            assertEquals(type,p.network);assertEquals("abc==",p.publicKey);assertEquals("cover.test",p.sni)
            assertEquals("bridge",p.serviceName);assertEquals("/path",p.path);assertEquals("auto",p.xhttpMode)
        }
    }

    @Test fun splitHttpAliasRetainsXhttpSettingsFromSavedProfiles() {
        val profile = requireNotNull(VlessFmt.parse(
            "vless://id@example.test:443?type=splithttp&host=cover.test&path=%2Fedge&mode=stream-one&extra=%7B%22noGRPCHeader%22%3Atrue%7D"
        ))
        val stream = StreamSettingsBean()

        assertEquals("cover.test", CoreOutboundBuilder.populateTransportSettings(stream, profile))
        assertEquals("xhttp", stream.network)
        val settings = requireNotNull(stream.xhttpSettings)
        assertEquals("cover.test", settings.host)
        assertEquals("/edge", settings.path)
        assertEquals("stream-one", settings.mode)
        assertTrue((settings.extra as JsonObject).get("noGRPCHeader").asBoolean)
        assertEquals("xhttp", VlessFmt.getQueryDic(profile)["type"])
    }

    @Test fun rawAliasRetainsTcpHeaderSettings() {
        val profile = requireNotNull(VlessFmt.parse(
            "vless://id@example.test:443?type=raw&headerType=http&host=cover.test&path=%2Fedge"
        ))
        val stream = StreamSettingsBean()

        assertEquals("cover.test", CoreOutboundBuilder.populateTransportSettings(stream, profile))
        assertEquals("tcp", stream.network)
        val header = requireNotNull(stream.tcpSettings).header
        assertEquals("http", header.type)
        assertEquals(listOf("/edge"), requireNotNull(header.request).path)
        assertEquals("tcp", VlessFmt.getQueryDic(profile)["type"])
    }
}
