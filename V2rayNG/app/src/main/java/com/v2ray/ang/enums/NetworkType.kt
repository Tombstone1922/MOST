package com.v2ray.ang.enums

enum class NetworkType(val type: String) {
    TCP("tcp"),
    KCP("kcp"),
    WS("ws"),
    HTTP_UPGRADE("httpupgrade"),
    XHTTP("xhttp"),
    HTTP("http"),
    H2("h2"),

    //QUIC("quic"),
    GRPC("grpc"),
    HYSTERIA("hysteria");

    companion object {
        fun canonicalName(type: String?): String = when (type) {
            "raw", "", null -> TCP.type
            "splithttp" -> XHTTP.type
            else -> type
        }

        fun fromString(type: String?): NetworkType {
            val canonical = canonicalName(type)
            return entries.find { it.type == canonical } ?: TCP
        }
    }
}
