package com.v2ray.ang.core

/** User intent is independent of the current working profile chosen by the daemon. */
data class MostRouteSelection(
    val enabled: Boolean = false,
    val country: String = "",
    val groupId: String = "",
    val preferredGuid: String = "",
    val requestId: String = "",
    val directOnly: Boolean = false,
)

data class MostRouteCandidate(
    val guid: String,
    val country: String,
    val groupId: String,
    val network: String,
    val bridge: Boolean,
)

/** Pure metadata policy. Measured exit-country checks remain in the watchdog. */
object MostRoutePolicy {
    private val destinations = mapOf(
        "nl" to "🇳🇱|нидерланд|голланд|netherlands|holland",
        "de" to "🇩🇪|германи|germany",
        "pl" to "🇵🇱|польш|poland",
        "fi" to "🇫🇮|финлянд|finland",
        "al" to "🇦🇱|албани|albania",
        "ee" to "🇪🇪|эстони|estonia",
    )
    val countries = destinations.keys.toList() + "msk"

    private const val TOKEN_START = "(?<![\\p{L}\\p{N}])"
    private const val TOKEN_END = "(?![\\p{L}\\p{N}])"
    private val foreignCountryLabels = destinations.mapValues { (code, names) ->
        Regex("(?:$names|$TOKEN_START$code$TOKEN_END)", RegexOption.IGNORE_CASE)
    }
    private val moscowLabel = Regex("🇷🇺|москва|россия|russia|${TOKEN_START}(?:msk|мск)$TOKEN_END", RegexOption.IGNORE_CASE)
    private val moscowBridgePrefix = Regex("${TOKEN_START}(?:msk|мск|москва)\\s*(?:→|->|[-_–—])\\s*", RegexOption.IGNORE_CASE)
    private val bridgeMarker = Regex("${TOKEN_START}(?:bridge|мост(?:ов(?:ое|ой|ая|ые))?)$TOKEN_END[\\s:_–—-]*", RegexOption.IGNORE_CASE)
    private val destinationFlags = destinations.mapValues { (_, names) -> names.substringBefore('|') }
    private val bridgeFlagPrefix = Regex("🇷🇺\\s*(?:(?:→|->|·|/)\\s*)?")
    private val countryDomains = countries.associateWith { code -> Regex("(?:^|\\.)${code}\\d*(?:\\.|$)") }

    private fun bridgeDestination(label: String): String? {
        for (prefix in listOfNotNull(bridgeMarker.find(label), moscowBridgePrefix.find(label))) {
            val destination = label.substring(prefix.range.last + 1)
            foreignCountryLabels.entries.firstOrNull { (_, pattern) -> pattern.matchAt(destination, 0) != null }
                ?.let { return it.key }
        }
        for (prefix in bridgeFlagPrefix.findAll(label)) {
            val end = prefix.range.last + 1
            destinationFlags.entries.firstOrNull { (_, flag) -> label.startsWith(flag, end) }?.let { return it.key }
        }
        return null
    }

    fun flags(country: String, bridge: Boolean): String {
        val destination = if (country == "msk") "🇷🇺" else destinationFlags[country].orEmpty()
        return if (bridge && country in destinationFlags) "🇷🇺$destination" else destination
    }

    fun isBridge(label: String, server: String? = null): Boolean =
        bridgeMarker.containsMatchIn(label) || bridgeDestination(label) != null ||
            (countryDomains.getValue("msk").containsMatchIn(server.orEmpty().lowercase(java.util.Locale.ROOT)) &&
                country(label, server) in destinations)

    fun country(label: String, server: String?): String {
        bridgeDestination(label)?.let { return it }
        foreignCountryLabels.entries.firstOrNull { (_, pattern) -> pattern.containsMatchIn(label) }?.let { return it.key }
        if (moscowLabel.containsMatchIn(label)) return "msk"
        val domain = server.orEmpty().lowercase(java.util.Locale.ROOT)
        return countryDomains.entries.firstOrNull { (_, pattern) -> pattern.containsMatchIn(domain) }?.key.orEmpty()
    }

    fun eligible(selection: MostRouteSelection, candidates: List<MostRouteCandidate>): List<MostRouteCandidate> =
        if (!selection.enabled || selection.country !in countries) emptyList() else candidates.filter {
            it.country == selection.country && it.bridge != selection.directOnly &&
                (selection.groupId.isBlank() || it.groupId == selection.groupId)
        }
            .distinctBy { it.guid }
            .sortedWith(compareBy<MostRouteCandidate> { it.bridge }.thenBy {
                when (it.network.lowercase(java.util.Locale.ROOT)) { "tcp", "raw", "" -> 0; "xhttp", "splithttp" -> 1; "grpc" -> 2; else -> 3 }
            }.thenBy { it.guid })

    fun choose(selection: MostRouteSelection, candidates: List<MostRouteCandidate>, tried: Set<String> = emptySet(), preferred: String = ""): String? {
        val eligible = eligible(selection, candidates).filterNot { it.guid in tried }
        return eligible.firstOrNull { it.guid == preferred }?.guid ?: eligible.firstOrNull()?.guid
    }

    fun countryCounts(candidates: List<MostRouteCandidate>, directOnly: Boolean): Map<String, Int> =
        candidates.filter { it.bridge != directOnly }.distinctBy { it.guid }.groupingBy { it.country }.eachCount()

    fun requestedGuid(selection: MostRouteSelection, appliedRequest: String, current: String): String =
        if (selection.requestId != appliedRequest && selection.preferredGuid.isNotBlank()) selection.preferredGuid else current

    fun exitMatches(country: String, measured: String): Boolean =
        measured.isBlank() || measured.equals(if (country == "msk") "RU" else country, ignoreCase = true)
}
