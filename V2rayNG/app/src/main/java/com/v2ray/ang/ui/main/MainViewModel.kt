package com.v2ray.ang.ui.main

import com.v2ray.ang.dto.SubscriptionFailure
import com.v2ray.ang.dto.SubscriptionRequestException

import android.app.Application
import androidx.lifecycle.ViewModel
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.viewModelScope
import com.v2ray.ang.AppConfig
import com.v2ray.ang.R
import com.v2ray.ang.dto.ConnectionTestResult
import com.v2ray.ang.dto.GroupMapItem
import com.v2ray.ang.dto.LocateTarget
import com.v2ray.ang.dto.RealPingResult
import com.v2ray.ang.dto.TestServiceMessage
import com.v2ray.ang.dto.entities.ProfileItem
import com.v2ray.ang.dto.entities.ServersCache
import com.v2ray.ang.dto.entities.SubscriptionCache
import com.v2ray.ang.extension.delay
import com.v2ray.ang.extension.isComplexType
import com.v2ray.ang.extension.matchesPattern
import com.v2ray.ang.extension.moveItem
import com.v2ray.ang.ui.base.BaseViewModel
import com.v2ray.ang.util.LogUtil
import com.v2ray.ang.fmt.ImportTextParser
import com.v2ray.ang.fmt.ImportTextPreview
import com.v2ray.ang.fmt.ImportTextIssue
import com.v2ray.ang.dto.MostImportResult
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.util.concurrent.ConcurrentHashMap
import java.util.regex.PatternSyntaxException

private fun applyTestDelayResults(
    servers: List<ServersCache>,
    updates: Map<String, Long>,
): List<ServersCache> = servers.map { server ->
    val delayMillis = updates[server.guid]
    if (delayMillis == null || delayMillis == server.testDelayMillis) {
        server
    } else {
        server.copy(testDelayMillis = delayMillis)
    }
}

private fun applyTestDelayResultsToRows(
    rows: List<ServerRowUiModel>,
    updates: Map<String, Long>,
): List<ServerRowUiModel> = rows.map { row ->
    val delayMillis = updates[row.guid]
    if (delayMillis == null || delayMillis == row.testDelayMillis) {
        row
    } else {
        row.copy(testDelayMillis = delayMillis)
    }
}

class MainViewModel(
    application: Application,
    private val dataSource: MainDataSource,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
    private val defaultDispatcher: CoroutineDispatcher = Dispatchers.Default,
) : BaseViewModel(application) {

    private val preloadDispatcher: CoroutineDispatcher = ioDispatcher.limitedParallelism(1)

    // ---------- UI state ----------
    private val _uiState = MutableStateFlow(
        MainUiState(
            selectedGroupId = dataSource.getSelectedSubscriptionId(),
            selectedGuid = dataSource.getSelectServer(),
            confirmRemove = dataSource.getConfirmRemove(),
            doubleColumnDisplay = dataSource.getDoubleColumnDisplay()
        )
    )
    val uiState: StateFlow<MainUiState> = _uiState.asStateFlow()

    // ---------- Keyword filtering ----------
    @Volatile
    private var keywordFilter: String = ""
    private var filterJob: Job? = null
    private var mostImportPreviewJob: Job? = null
    private var mostImportJob: Job? = null
    private var mostUpdateJob: Job? = null
    private var mostRouteJob: Job? = null
    private var ruleStateJob: Job? = null
    private var ruleApplyTimeout: Job? = null
    @Volatile private var mostRouteChange = 0L

    // ---------- Groups & cache ----------
    private val cacheMutex = Mutex()
    private val groupDataCache = mutableMapOf<String, List<ServersCache>>()
    private val groupUiFlows = ConcurrentHashMap<String, MutableStateFlow<ServerGroupUiState>>()
    private val groupServerFlows = ConcurrentHashMap<String, StateFlow<List<ServersCache>>>()
    private val groupLoadMutexes = ConcurrentHashMap<String, Mutex>()
    private val serverOrderPersistenceJobs = mutableMapOf<String, Job>()

    private var setupGroupJob: Job? = null
    private var preloadJob: Job? = null
    private var selectedGroupLoadJob: Job? = null
    private var reloadJob: Job? = null
    private var testResultFlushJob: Job? = null
    private val pendingTestResults = linkedMapOf<String, Long>()

    private val testRequests = MainTestRequests()
    private var bulkTestJob: Job? = null

    private val initialPageReady = CompletableDeferred<Unit>()
    private val selectedProfileRefresh = MutableStateFlow(0)
    private val favoritesMutex = Mutex()

    // ---------- Service events ----------
    init {
        viewModelScope.launch(ioDispatcher) {
            _uiState.update { it.copy(autoRecovery = dataSource.getAutoRecovery(), backupGuid = dataSource.getBackupGuid()) }
        }
        collectServiceEvents()
        setupGroupTab()
        viewModelScope.launch(ioDispatcher) {
            try {
                favoritesMutex.withLock {
                    val favorites = dataSource.getFavoriteGuids()
                    _uiState.update { it.copy(favoriteGuids = favorites) }
                }
            } catch (cancelled: CancellationException) { throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "MOST load favorites failed", error)
                toastError(R.string.toast_failure)
            }
        }
        viewModelScope.launch {
            combine(uiState.map { it.selectedGuid }.distinctUntilChanged(), selectedProfileRefresh) { guid, _ -> guid }.collectLatest { guid ->
                try {
                    val profile = withContext(ioDispatcher) { guid?.let(dataSource::decodeServerConfig) }
                    _uiState.update { it.copy(selectedProfile = profile) }
                } catch (cancelled: CancellationException) { throw cancelled
                } catch (error: Exception) {
                    LogUtil.e(AppConfig.TAG, "MOST selected profile load failed: $guid", error)
                    _uiState.update { it.copy(selectedProfile = null) }
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun collectServiceEvents() {
        viewModelScope.launch {
            dataSource.mainServiceEvent.collect { event ->
                handleServiceEvent(event)
            }
        }
    }

    private fun checkMostUpdates() {
        if (mostUpdateJob?.isActive == true) return
        mostUpdateJob = viewModelScope.launch(ioDispatcher) {
            try {
                val available = dataSource.checkMostAppUpdate()
                _uiState.update { it.copy(appUpdateAvailable = available) }
            } catch (cancelled: CancellationException) { throw cancelled
            } catch (error: Exception) { LogUtil.w(AppConfig.TAG, "MOST update discovery: ${error.javaClass.simpleName}") }
        }
    }

    private fun handleServiceEvent(event: MainServiceEvent) {
        when (event) {
            is MainServiceEvent.MostHealth -> {
                if (uiState.value.isRunning && (uiState.value.mostRoute.requestId.isBlank() ||
                    event.value.routeRequestId == uiState.value.mostRoute.requestId)) {
                    _uiState.update { it.copy(health = event.value,
                        connectionFailure = if (event.value.state == com.v2ray.ang.dto.MostLinkState.ONLINE) null else it.connectionFailure) }
                    if (event.value.guid.isNotBlank() && event.value.guid != uiState.value.selectedGuid) refreshSelectedGuid()
                }
            }
            MainServiceEvent.StateRunning -> { updateRunningState(true, clearTestingText = false); refreshRuleState() }
            MainServiceEvent.StateNotRunning -> updateRunningState(false, clearTestingText = false)
            MainServiceEvent.StateStartSuccess -> {
                _uiState.update { it.copy(rulesApplying = false) }; refreshRuleState()
                toastSuccess(R.string.toast_services_success)
                updateRunningState(true)
            }

            is MainServiceEvent.StateStartFailure -> {
                _uiState.update { it.copy(rulesApplying = false) }
                val message = if (event.message == "most-no-route") R.string.most_route_none else R.string.most_route_start_failed
                toastError(message)
                updateRunningState(false)
                _uiState.update { it.copy(connectionFailure = message) }
            }

            MainServiceEvent.StateStopSuccess -> updateRunningState(false)
            is MainServiceEvent.MeasureDelayResult -> {
                if (!uiState.value.isRunning || !testRequests.completeCurrent(event.requestId)) return
                _uiState.update { it.copy(isTesting = testRequests.isTesting, status = MainStatus.ConnectionTest(event.result)) }
            }

            is MainServiceEvent.MeasureConfigSuccess -> {
                event.result.health?.let { health ->
                    _uiState.update { state ->
                        val check = state.countryCheck
                        if (check?.requestId == event.requestId && check.running) {
                            state.copy(countryCheck = check.copy(results = check.results + (health.guid to health)))
                        } else state
                    }
                    return
                }
                val request = testRequests.bulk?.takeIf { it.id == event.requestId } ?: return
                queueTestResult(event.result, request)
            }

            is MainServiceEvent.MeasureConfigNotify -> {
                if (event.requestId == testRequests.bulk?.id) {
                    _uiState.update { it.copy(status = MainStatus.TestProgress(event.progress)) }
                }
            }

            is MainServiceEvent.MeasureConfigFinish -> {
                if (finishCountryCheck(event.requestId)) return
                val request = testRequests.bulk?.takeIf { it.id == event.requestId } ?: return
                val scheduledFlush = testResultFlushJob
                testResultFlushJob = viewModelScope.launch {
                    scheduledFlush?.cancelAndJoin()
                    if (testRequests.bulk?.id != request.id) return@launch
                    flushPendingTestResults(request)
                    onTestsFinished(request.id)
                }
            }

            is MainServiceEvent.MeasureDelayCancelled -> {
                if (testRequests.completeCurrent(event.requestId)) resetTestStatus()
            }

            is MainServiceEvent.MeasureConfigCancelled -> {
                if (finishCountryCheck(event.requestId)) return
                if (testRequests.completeBulk(event.requestId) != null) {
                    cancelPendingTestResults()
                    resetTestStatus()
                }
            }
        }
    }

    private fun queueTestResult(result: RealPingResult, request: MainTestRequests.Bulk) {
        pendingTestResults[result.guid] = result.delayMillis
        if (testResultFlushJob?.isActive == true) return

        testResultFlushJob = viewModelScope.launch {
            while (pendingTestResults.isNotEmpty()) {
                delay(TEST_RESULT_FLUSH_INTERVAL_MS)
                flushPendingTestResults(request)
            }
        }
    }

    private suspend fun flushPendingTestResults(request: MainTestRequests.Bulk) {
        if (pendingTestResults.isEmpty()) return
        if (testRequests.bulk?.id != request.id) return

        val updates = cacheMutex.withLock {
            val drained = pendingTestResults.toMap()
            pendingTestResults.clear()
            groupDataCache[request.groupId]?.let { cached ->
                groupDataCache[request.groupId] = applyTestDelayResults(cached, drained)
            }
            drained
        }
        if (updates.isEmpty()) return
        if (testRequests.bulk?.id != request.id) return
        mutableServerGroupState(request.groupId).update { current ->
            current.copy(
                servers = applyTestDelayResults(current.servers, updates),
                rows = applyTestDelayResultsToRows(current.rows, updates),
            )
        }
    }

    internal fun formatStatus(status: MainStatus): String = when (status) {
        MainStatus.Disconnected -> dataSource.getString(R.string.connection_not_connected)
        MainStatus.Connected -> dataSource.getString(R.string.connection_connected)
        MainStatus.Testing -> dataSource.getString(R.string.connection_test_testing)
        is MainStatus.TestProgress -> dataSource.getString(
            R.string.connection_running_task_left,
            status.progress
        )

        is MainStatus.ConnectionTest -> formatConnectionTestResult(status.result)
    }

    private fun formatConnectionTestResult(result: ConnectionTestResult): String {
        val status = if (result.delayMillis >= 0) {
            val delay = dataSource.getString(R.string.server_test_delay_value, result.delayMillis)
            dataSource.getString(R.string.connection_test_available, delay)
        } else {
            val detail = result.errorMessage.ifBlank {
                dataSource.getString(R.string.connection_test_empty_message)
            }
            dataSource.getString(R.string.connection_test_error, detail)
        }

        if (result.delayMillis < 0 || (result.country == null && result.ipAddress == null)) {
            return status
        }

        val unknown = dataSource.getString(R.string.value_unknown)
        return "$status\n(${result.country ?: unknown}) ${result.ipAddress ?: unknown}"
    }

    // ---------- Public state accessors ----------
    fun serversForGroup(groupId: String): StateFlow<List<ServersCache>> =
        groupServerFlows.computeIfAbsent(groupId) {
            val groupState = mutableServerGroupState(groupId)
            groupState
                .map { it.servers }
                .stateIn(
                    scope = viewModelScope,
                    started = SharingStarted.WhileSubscribed(stopTimeoutMillis = 5_000),
                    initialValue = groupState.value.servers,
                )
        }

    internal fun serverGroupState(groupId: String): StateFlow<ServerGroupUiState> =
        mutableServerGroupState(groupId).asStateFlow()

    private fun mutableServerGroupState(groupId: String): MutableStateFlow<ServerGroupUiState> =
        groupUiFlows.computeIfAbsent(groupId) { MutableStateFlow(ServerGroupUiState()) }

    private fun currentServers(): List<ServersCache> =
        mutableServerGroupState(uiState.value.selectedGroupId).value.servers

    // ---------- Action handler ----------
    fun onAction(action: MainAction) {
        when (action) {
            MainAction.BeginRulesApply -> {
                _uiState.update { it.copy(rulesApplying = true) }
                ruleApplyTimeout?.cancel(); ruleApplyTimeout = viewModelScope.launch {
                    kotlinx.coroutines.delay(30_000); _uiState.update { it.copy(rulesApplying = false, connectionFailure = if (it.rulesPending) R.string.most_route_start_failed else it.connectionFailure) }; refreshRuleState()
                }
            }
            is MainAction.ChooseCountry -> chooseMostRoute(country = action.country)
            is MainAction.CheckCountry -> checkCountry(action.country)
            MainAction.DismissCountryCheck -> dismissCountryCheck()
            is MainAction.ShowDirectRoutes -> showMostDirectRoutes(action.enabled)
            MainAction.DismissSubscriptionFailure -> _uiState.update { it.copy(subscriptionFailure = null) }
            MainAction.CheckAppUpdates -> checkMostUpdates()
            MainAction.RefreshConnectionHealth -> dataSource.sendMsg2Service(AppConfig.MSG_MOST_HEALTH_REQUEST, "")
            is MainAction.SetAutoRecovery -> viewModelScope.launch(ioDispatcher) {
                dataSource.setAutoRecovery(action.enabled)
                _uiState.update { it.copy(autoRecovery = action.enabled) }
            }
            is MainAction.SetBackup -> viewModelScope.launch(ioDispatcher) {
                val guid = action.guid.takeUnless { it == uiState.value.backupGuid }.orEmpty()
                dataSource.setBackupGuid(guid)
                _uiState.update { it.copy(backupGuid = guid) }
            }
            is MainAction.OpenImport -> {
                if (!_uiState.value.importBusy) {
                    _uiState.update { it.copy(importOpen = true) }
                    action.text?.let(::changeMostImportText)
                }
            }
            is MainAction.ChangeImportText -> changeMostImportText(action.text)
            is MainAction.AllowImportHttp -> if (!_uiState.value.importBusy) {
                _uiState.update { it.copy(importAllowHttp = action.allow) }
            }
            MainAction.ConfirmImport -> confirmMostImport()
            MainAction.DismissImport -> if (!_uiState.value.importBusy) {
                _uiState.update {
                    if (it.importResult == null) it.copy(importOpen = false)
                    else it.copy(importOpen = false, importText = "", importResult = null,
                        importAllowHttp = false, importPreview = ImportTextPreview(issue = ImportTextIssue.EMPTY))
                }
            }
            is MainAction.ToggleFavorite -> toggleFavorite(action.guid)
            is MainAction.ImportSubscription -> importMostSubscription(action.address, action.allowHttp)
            MainAction.Initialize -> initialize()
            MainAction.RefreshGroups -> setupGroupTab(forceRefresh = true)
            MainAction.TestAllServers -> testAllRealPing(true)
            MainAction.TestRealAllServers -> testAllRealPing()
            MainAction.CancelTesting -> cancelAllPing()
            MainAction.RemoveAllServers -> removeAllServerAsync()
            MainAction.RemoveDuplicateServers -> removeDuplicateServerAsync()
            MainAction.RemoveInvalidServers -> removeInvalidServerAsync()
            MainAction.SortByTestResults -> sortByTestResultsAsync()
            MainAction.UpdateSubscriptions -> importConfigViaSub("")
            is MainAction.UpdateSubscription -> importConfigViaSub(action.guid)
            is MainAction.DeleteSubscription -> {
                if (uiState.value.isRunning) toastError(R.string.most_ux_stop_before_delete)
                else viewModelScope.launch(ioDispatcher) {
                    try {
                        if (dataSource.deleteSubscription(action.guid)) setupGroupTab(forceRefresh = true).join()
                        else toastError(R.string.toast_failure)
                    } catch (cancelled: CancellationException) { throw cancelled }
                    catch (error: Exception) { LogUtil.e(AppConfig.TAG, "MOST subscription removal failed: group=${action.guid}", error); toastError(R.string.toast_failure) }
                }
            }
            is MainAction.RenameSubscription -> renameMostSubscription(action.guid, action.name)
            MainAction.ExportAll -> exportAllAsync()
            is MainAction.SelectGroup -> subscriptionIdChanged(action.groupId)
            is MainAction.SelectServer -> updateSelectedGuid(action.guid)
            is MainAction.RemoveServer -> removeServerAndRefresh(action.guid)
            is MainAction.Search -> filterConfig(action.query)
            is MainAction.ImportBatchConfig -> importBatchConfig(action.configText)
            MainAction.LocateHandled -> consumeLocateTarget()
            is MainAction.ShareQRCode -> {
                val bitmap = dataSource.share2QRCode(action.guid)
                _uiState.update { it.copy(shareQRCodeBitmap = bitmap) }
            }

            MainAction.DismissQRCodeDialog -> {
                _uiState.update { it.copy(shareQRCodeBitmap = null) }
            }

            MainAction.ApplyRules,
            MainAction.ToggleService,
            MainAction.TestCurrentServer,
            MainAction.ImportQRcode,
            MainAction.ImportClipboard,
            MainAction.PasteMostImport,
            MainAction.ImportConfigLocal,
            is MainAction.ImportManually,
            MainAction.RestartService,
            MainAction.LocateSelectedServer,
            is MainAction.EditServer,
            is MainAction.ShareClipboard,
            is MainAction.ShareFullContent -> {
                // Handled by Activity via its onAction lambda
            }
        }
    }

    // ---------- Initialization ----------
    fun initialize() {
        viewModelScope.launch(preloadDispatcher) {
            try {
                initialPageReady.await()
                delay(32)
                dataSource.initAssets()
                dataSource.syncSubscriptions()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "Main background initialization failed", error)
            }
        }
    }

    fun refreshRuleState() {
        ruleStateJob?.cancel()
        ruleStateJob = viewModelScope.launch {
            try {
                val pending = withContext(ioDispatcher) { dataSource.hasPendingRules() }
                _uiState.update { it.copy(rulesPending = pending, rulesApplying = it.rulesApplying && pending) }
            } catch (cancelled: CancellationException) { throw cancelled }
            catch (error: Exception) { LogUtil.e(AppConfig.TAG, "MOST rule status read failed: component=main", error) }
        }
    }

    fun refreshUiSettings() {
        refreshRuleState()
        _uiState.update {
            it.copy(
                confirmRemove = dataSource.getConfirmRemove(),
                doubleColumnDisplay = dataSource.getDoubleColumnDisplay()
            )
        }
    }

    // ---------- Group & server loading ----------
    private suspend fun buildServersCache(guids: List<String>): List<ServersCache> =
        guids.mapNotNull { guid ->
            currentCoroutineContext().ensureActive()
            val profile = dataSource.decodeServerConfig(guid) ?: return@mapNotNull null
            val affiliation = dataSource.decodeAffiliationInfo(guid)
            ServersCache(
                guid = guid,
                profile = profile.copy(),
                testDelayMillis = affiliation?.testDelayMillis ?: 0L
            )
        }

    private suspend fun loadGroup(
        groupId: String,
        forceRefresh: Boolean = false
    ): List<ServersCache> {
        val loadMutex = groupLoadMutexes.computeIfAbsent(groupId) { Mutex() }
        return loadMutex.withLock {
            if (!forceRefresh) {
                cacheMutex.withLock { groupDataCache[groupId]?.let { return@withLock it } }
            }
            val servers = buildServersCache(dataSource.getServerGuidList(groupId))
            currentCoroutineContext().ensureActive()
            cacheMutex.withLock { groupDataCache[groupId] = servers }
            servers
        }
    }

    private fun applyKeywordFilter(servers: List<ServersCache>): List<ServersCache> {
        val keyword = keywordFilter.trim()
        if (keyword.isEmpty()) return servers
        val regex = try {
            Regex(keyword, RegexOption.IGNORE_CASE)
        } catch (_: PatternSyntaxException) {
            return servers
        }
        return servers.filter { cache ->
            val profile = cache.profile
            profile.remarks.matchesPattern(regex, keyword) ||
                    profile.description.orEmpty().matchesPattern(regex, keyword) ||
                    profile.server.orEmpty().matchesPattern(regex, keyword) ||
                    profile.configType.name.matchesPattern(regex, keyword)
        }
    }

    private fun updateGroupUi(groupId: String, servers: List<ServersCache>) {
        val filteredServers = applyKeywordFilter(servers)
        mutableServerGroupState(groupId).value = ServerGroupUiState(
            servers = filteredServers,
            rows = buildServerRows(groupId, filteredServers)
        )
    }

    private fun buildServerRows(groupId: String, servers: List<ServersCache>): List<ServerRowUiModel> {
        val subscriptionRemarks = if (groupId.isEmpty()) {
            servers.asSequence()
                .map { it.profile.subscriptionId }
                .filter { it.isNotEmpty() }
                .distinct()
                .associateWith { subscriptionId ->
                    dataSource.getSubscriptionItem(subscriptionId)?.remarks.orEmpty()
                }
        } else {
            emptyMap()
        }
        return servers.map { server ->
            buildServerRowUiModel(
                server = server,
                subscriptionRemarks = subscriptionRemarks[server.profile.subscriptionId].orEmpty()
            )
        }
    }

    private var renameSubscriptionJob: Job? = null

    private fun renameMostSubscription(guid: String, value: String) {
        renameSubscriptionJob?.cancel()
        renameSubscriptionJob = viewModelScope.launch(ioDispatcher) {
            try {
                val name = value.trim()
                if (!MostPresentation.validSubscriptionName(name)) {
                    toastError(R.string.most_subscription_name_rules)
                    return@launch
                }
                val items = dataSource.getSubscriptions()
                if (items.none { it.guid == guid && it.subscription.url.isNotBlank() }) return@launch
                if (items.any { it.guid != guid && it.subscription.remarks.trim().equals(name, ignoreCase = true) }) {
                    toastError(R.string.msg_remark_is_duplicate)
                    return@launch
                }
                if (dataSource.renameSubscription(guid, name)) setupGroupTab(forceRefresh = true).join()
                else toastError(R.string.toast_failure)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "MOST subscription rename failed: $guid", error)
                toastError(R.string.toast_failure)
            }
        }
    }

    fun getSubscriptions(): List<SubscriptionCache> = dataSource.getSubscriptions()

    private fun resolveSelectedGroup(groups: List<GroupMapItem>, current: String = uiState.value.selectedGroupId): String {
        val resolved = when {
            groups.isEmpty() -> ""
            groups.any { it.id == current } -> current
            else -> groups.first().id
        }
        if (resolved != current) {
            dataSource.setSelectedSubscriptionId(resolved)
        }
        return resolved
    }

    private fun radialPreloadOrder(groups: List<GroupMapItem>, selectedIndex: Int): List<String> {
        if (groups.isEmpty()) return emptyList()
        val result = ArrayList<String>((groups.size - 1).coerceAtLeast(0))
        for (distance in 1 until groups.size) {
            val right = selectedIndex + distance
            val left = selectedIndex - distance
            if (right in groups.indices) result += groups[right].id
            if (left in groups.indices) result += groups[left].id
        }
        return result
    }

    fun setupGroupTab(forceRefresh: Boolean = false): Job {
        setupGroupJob?.cancel()
        preloadJob?.cancel()
        selectedGroupLoadJob?.cancel()

        return viewModelScope.launch(ioDispatcher) {
            try {
                if (forceRefresh) {
                    cacheMutex.withLock { groupDataCache.clear() }
                }
                val subscriptions = dataSource.getSubscriptions()
                val titles = MostPresentation.subscriptionTitles(
                    subscriptions.filter { it.guid.isNotEmpty() }.map { Triple(it.guid, it.subscription.remarks, it.subscription.url) },
                    dataSource.getString(R.string.most_subscription_fallback),
                    dataSource.getString(R.string.most_local_profiles),
                )
                val groups = subscriptions.map {
                    GroupMapItem(id = it.guid, remarks = titles[it.guid] ?: it.subscription.remarks)
                }
                val subscriptionRows = subscriptions.filter { it.guid.isNotEmpty() }.map {
                    MostSubscriptionUiModel(it.guid, titles.getValue(it.guid),
                        MostPresentation.subscriptionHost(it.subscription.url),
                        dataSource.getServerGuidList(it.guid).size, it.subscription.enabled, it.subscription.lastUpdated)
                }
                val selectedGroup = resolveSelectedGroup(groups,
                    if (forceRefresh) dataSource.getSelectedSubscriptionId() else uiState.value.selectedGroupId)
                val route = dataSource.getMostRouteSelection()
                val direct = dataSource.getMostDirectRoutes()
                val counts = com.v2ray.ang.core.MostRoutePolicy.countryCounts(dataSource.getMostRouteCandidates(selectedGroup), direct)
                val countries = com.v2ray.ang.core.MostRoutePolicy.countries.mapNotNull { code ->
                    counts[code]?.let { MostCountryUiModel(code, it) }
                }
                val validIds = groups.mapTo(HashSet()) { it.id }
                groupUiFlows.keys.removeAll { it !in validIds }
                groupServerFlows.keys.removeAll { it !in validIds }
                groupLoadMutexes.keys.removeAll { it !in validIds }

                favoritesMutex.withLock {
                    val favorites = if (forceRefresh) dataSource.getFavoriteGuids() else uiState.value.favoriteGuids
                    _uiState.update {
                        it.copy(
                            groups = groups,
                            subscriptions = subscriptionRows,
                            mostRoute = route,
                            directRoutes = direct,
                            routeCountries = countries,
                            selectedGroupId = selectedGroup,
                            selectedGuid = dataSource.getSelectServer(),
                            favoriteGuids = favorites,
                        )
                    }
                }
                groups.forEach { mutableServerGroupState(it.id) }
                if (forceRefresh) selectedProfileRefresh.update { it + 1 }

                if (groups.isEmpty()) {
                    cacheMutex.withLock { groupDataCache.clear() }
                    return@launch
                }

                val selectedServers = loadGroup(selectedGroup, forceRefresh)
                updateGroupUi(selectedGroup, selectedServers)

                if (!initialPageReady.isCompleted) {
                    initialPageReady.complete(Unit)
                }

                val selectedIndex =
                    groups.indexOfFirst { it.id == selectedGroup }.coerceAtLeast(0)
                val preloadOrder = radialPreloadOrder(groups, selectedIndex)
                preloadJob = viewModelScope.launch(preloadDispatcher) {
                    preloadOrder.forEach { groupId ->
                        ensureActive()
                        delay(32)
                        val servers = loadGroup(groupId, forceRefresh)
                        updateGroupUi(groupId, servers)
                    }
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "Failed to set up group tabs", error)
            } finally {
                if (!initialPageReady.isCompleted) {
                    initialPageReady.complete(Unit)
                }
            }
        }.also { setupGroupJob = it }
    }

    // ---------- Business actions (coroutine-based) ----------
    private fun toggleFavorite(guid: String) {
        viewModelScope.launch(ioDispatcher) {
            favoritesMutex.withLock {
                try {
                    val next = MostPresentation.toggleFavorite(dataSource.getFavoriteGuids(), guid)
                    dataSource.setFavoriteGuids(next)
                    _uiState.update { it.copy(favoriteGuids = next) }
                } catch (cancelled: CancellationException) { throw cancelled
                } catch (error: Exception) {
                    LogUtil.e(AppConfig.TAG, "MOST persist favorite failed: $guid", error)
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun changeMostImportText(text: String) {
        if (_uiState.value.importBusy) return
        mostImportPreviewJob?.cancel()
        _uiState.update { it.copy(importText = text, importAllowHttp = false, importAnalyzing = true,
            importError = null, importResult = null) }
        mostImportPreviewJob = viewModelScope.launch {
            val preview = withContext(defaultDispatcher) { ImportTextParser.parse(text) }
            _uiState.update { it.copy(importPreview = preview, importAnalyzing = false) }
        }
    }

    private fun confirmMostImport() {
        val state = _uiState.value
        if (!state.canImport || _isLoading.value || mostImportJob?.isActive == true) return
        _uiState.update { it.copy(importBusy = true, importError = null) }
        _isLoading.value = true
        mostImportJob = viewModelScope.launch {
            try {
                val preview = state.importPreview
                val result = if (preview.subscription != null) withContext(ioDispatcher) {
                    val updated = dataSource.importMostSubscription(preview.subscription, state.importAllowHttp)
                    if (updated.configCount <= 0 || updated.failureCount != 0) {
                        throw SubscriptionRequestException(updated.failure ?: SubscriptionFailure.NO_PROFILES)
                    }
                    val group = MostPresentation.importedGroup(preview.subscription,
                        dataSource.getSubscriptions().map { it.guid to it.subscription.url }, state.selectedGroupId)
                    MostImportResult(updated.configCount, 0, group)
                } else dataSource.importMostProfiles(preview.profiles)
                withContext(ioDispatcher) {
                    dataSource.setSelectedSubscriptionId(result.groupId)
                    if (dataSource.getSelectServer() == null) result.firstGuid?.let(dataSource::setSelectServer)
                }
                setupGroupTab(forceRefresh = true).join()
                _uiState.update { it.copy(importResult = result.copy(duplicates = result.duplicates + preview.duplicates), subscriptionFailure = null) }
            } catch (cancelled: CancellationException) { throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "MOST link import failed: ${error.javaClass.simpleName}")
                val message = (error as? SubscriptionRequestException)?.failure?.messageRes ?: R.string.most_import_retry
                _uiState.update { it.copy(importError = message,
                    subscriptionFailure = (error as? SubscriptionRequestException)?.failure) }
            } finally {
                _uiState.update { it.copy(importBusy = false) }
                _isLoading.value = false
            }
        }
    }

    private fun importMostSubscription(address: String, allowHttp: Boolean) {
        if (!MostPresentation.validSubscription(address, allowHttp)) {
            toastError(R.string.most_invalid_url)
            return
        }
        launchLoading {
            try {
                val (result, importedGroup) = withContext(ioDispatcher) {
                    val result = dataSource.importMostSubscription(address, allowHttp)
                    val group = MostPresentation.importedGroup(
                        address,
                        dataSource.getSubscriptions().map { it.guid to it.subscription.url },
                        uiState.value.selectedGroupId,
                    )
                    dataSource.setSelectedSubscriptionId(group)
                    result to group
                }
                _uiState.update { it.copy(selectedGroupId = importedGroup) }
                setupGroupTab(forceRefresh = true)
                refreshSelectedGuid()
                if (result.configCount > 0) toastSuccess(R.string.most_imported)
                else toastError(R.string.most_import_failed)
            } catch (cancelled: CancellationException) { throw cancelled
            } catch (error: Exception) {
                // Network exceptions can contain a private subscription URL.
                LogUtil.e(AppConfig.TAG, "MOST subscription import failed: ${error.javaClass.simpleName}")
                toastError((error as? SubscriptionRequestException)?.failure?.messageRes ?: R.string.most_import_error)
            }
        }
    }

    private fun importBatchConfig(configText: String) {
        launchLoading {
            withContext(ioDispatcher) {
                try {
                    val (count, countSub) = dataSource.importBatchConfig(
                        configText, uiState.value.selectedGroupId, true
                    )
                    when {
                        count > 0 -> {
                            toast(dataSource.getString(R.string.title_import_config_count, count))
                            setupGroupTab(forceRefresh = true)
                        }

                        countSub > 0 -> setupGroupTab(forceRefresh = true)
                        else -> toastError(R.string.toast_failure)
                    }
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (e: Exception) {
                    LogUtil.e(AppConfig.TAG, "Failed to import batch config", e)
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun importConfigViaSub(subId: String = uiState.value.selectedGroupId) {
        launchLoading {
            withContext(ioDispatcher) {
                try {
                    val result = if (subId.isEmpty()) {
                        dataSource.updateConfigViaSubAll()
                    } else {
                        val item = dataSource.getSubscriptionItem(subId) ?: return@withContext
                        dataSource.updateConfigViaSub(SubscriptionCache(subId, item))
                    }
                    _uiState.update { it.copy(subscriptionFailure = result.failure) }
                    when {
                        result.successCount == 0 && result.failure != null ->
                            toastError(result.failure.messageRes)

                        result.successCount + result.failureCount + result.skipCount == 0 ->
                            toast(R.string.title_update_subscription_no_subscription)

                        result.successCount > 0 && result.failureCount + result.skipCount == 0 ->
                            toast(
                                getQuantityString(
                                    R.plurals.title_update_config_count,
                                    result.configCount,
                                    result.configCount,
                                )
                            )

                        else ->
                            toast(dataSource.getString(R.string.title_update_subscription_result, result.configCount, result.successCount, result.failureCount, result.skipCount))
                    }
                    if (result.configCount > 0) {
                        setupGroupTab(forceRefresh = true)
                        refreshSelectedGuid()
                    }
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (e: Exception) {
                    LogUtil.e(AppConfig.TAG, "Subscription update failed", e)
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun exportAllAsync() {
        launchLoading {
            withContext(ioDispatcher) {
                try {
                    val groupId = uiState.value.selectedGroupId
                    val list = if (groupId.isEmpty() && keywordFilter.isEmpty()) {
                        dataSource.getServerGuidList("")
                    } else {
                        currentServers().map { it.guid }
                    }
                    val ret = dataSource.shareNonCustomConfigsToClipboard(list)
                    if (ret > 0) {
                        toast(dataSource.getString(R.string.title_export_config_count, ret))
                    } else {
                        toastError(R.string.toast_failure)
                    }
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (e: Exception) {
                    LogUtil.e(AppConfig.TAG, "Export failed", e)
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun removeAllServerAsync() {
        launchLoading {
            withContext(ioDispatcher) {
                try {
                    val count =
                        if (uiState.value.selectedGroupId.isEmpty() && keywordFilter.isEmpty()) {
                            dataSource.removeAllServer()
                        } else {
                            val guids = currentServers().map { it.guid }
                            guids.forEach { dataSource.removeServer(it) }
                            guids.size
                        }
                    viewModelScope.launch(ioDispatcher) {
                        cacheMutex.withLock { groupDataCache.clear() }
                    }
                    setupGroupTab(forceRefresh = true)
                    toast(dataSource.getString(R.string.title_del_config_count, count))
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (e: Exception) {
                    LogUtil.e(AppConfig.TAG, "Delete all failed", e)
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun removeDuplicateServerAsync() {
        launchLoading {
            withContext(ioDispatcher) {
                try {
                    val seen = HashSet<ProfileItem>()
                    val duplicates = ArrayList<String>()
                    currentServers().forEach { server ->
                        val profile = server.profile
                        if (!profile.configType.isComplexType()) {
                            val identity = profile.duplicateIdentity()
                            if (!seen.add(identity)) duplicates += server.guid
                        }
                    }
                    duplicates.forEach { dataSource.removeServer(it) }
                    setupGroupTab(forceRefresh = true)
                    toast(dataSource.getString(R.string.title_del_duplicate_config_count, duplicates.size))
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (e: Exception) {
                    LogUtil.e(AppConfig.TAG, "Delete duplicate failed", e)
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun removeInvalidServerAsync() {
        launchLoading {
            withContext(ioDispatcher) {
                try {
                    val count = removeInvalidServerInternal()
                    viewModelScope.launch(ioDispatcher) {
                        cacheMutex.withLock { groupDataCache.clear() }
                        setupGroupTab(forceRefresh = true)
                    }
                    toast(dataSource.getString(R.string.title_del_config_count, count))
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (e: Exception) {
                    LogUtil.e(AppConfig.TAG, "Delete invalid failed", e)
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun removeInvalidServerInternal(): Int {
        val visibleServersOnly =
            uiState.value.selectedGroupId.isNotEmpty() || keywordFilter.isNotBlank()
        return if (visibleServersOnly) {
            currentServers().sumOf { server ->
                dataSource.removeInvalidServerByGuid(server.guid)
            }
        } else {
            dataSource.removeInvalidServersInGroup("")
        }
    }

    private fun sortByTestResultsAsync() {
        launchLoading {
            withContext(ioDispatcher) {
                try {
                    sortByTestResultsInternal()
                    cacheMutex.withLock { groupDataCache.clear() }
                    setupGroupTab(forceRefresh = true)
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (e: Exception) {
                    LogUtil.e(AppConfig.TAG, "Sort by test results failed", e)
                    toastError(R.string.toast_failure)
                }
            }
        }
    }

    private fun sortByTestResultsInternal() {
        val subs = if (uiState.value.selectedGroupId.isEmpty()) {
            dataSource.getSubsList()
        } else {
            listOf(uiState.value.selectedGroupId)
        }
        subs.forEach { dataSource.sortByTestResultsForSub(it) }
    }

    fun subscriptionIdChanged(id: String) {
        if (_uiState.value.groups.none { it.id == id }) return
        mutableServerGroupState(id)
        if (uiState.value.selectedGroupId != id) {
            _uiState.update { it.copy(selectedGroupId = id, routeCountries = emptyList()) }
        }
        selectedGroupLoadJob?.cancel()
        selectedGroupLoadJob = viewModelScope.launch(ioDispatcher) {
            try {
                dataSource.setSelectedSubscriptionId(id)
                updateGroupUi(id, loadGroup(id))
                val direct = dataSource.getMostDirectRoutes()
                val counts = com.v2ray.ang.core.MostRoutePolicy.countryCounts(dataSource.getMostRouteCandidates(id), direct)
                val countries = com.v2ray.ang.core.MostRoutePolicy.countries.mapNotNull { code -> counts[code]?.let { MostCountryUiModel(code, it) } }
                _uiState.update { if (it.selectedGroupId == id && it.directRoutes == direct) it.copy(routeCountries = countries) else it }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "Failed to load selected group: $id", error)
            }
        }
    }

    fun reloadServerList() {
        val groupId = uiState.value.selectedGroupId
        selectedGroupLoadJob?.cancel()
        selectedGroupLoadJob = viewModelScope.launch(ioDispatcher) {
            updateGroupUi(groupId, loadGroup(groupId, forceRefresh = true))
        }
    }

    fun reloadAllGroups(groupIds: List<String>) {
        reloadJob?.cancel()
        reloadJob = viewModelScope.launch(preloadDispatcher) {
            val selected = uiState.value.selectedGroupId
            val order = buildList {
                if (selected in groupIds) add(selected)
                addAll(groupIds.filter { it != selected })
            }
            order.forEachIndexed { index, groupId ->
                ensureActive()
                if (index > 0) delay(32)
                updateGroupUi(groupId, loadGroup(groupId, forceRefresh = true))
            }
        }
    }

    fun filterConfig(keyword: String) {
        _uiState.update { it.copy(searchQuery = keyword) }
        if (keyword == keywordFilter) return
        keywordFilter = keyword
        filterJob?.cancel()
        filterJob = viewModelScope.launch(defaultDispatcher) {
            delay(300)
            val snapshot = cacheMutex.withLock { groupDataCache.toMap() }
            ensureActive()
            snapshot.forEach { (groupId, servers) ->
                ensureActive()
                updateGroupUi(groupId, servers)
            }
        }
    }

    /** Explicit profile selection disables country automation; persistence and IPC stay off the main thread. */
    fun updateSelectedGuid(guid: String) { chooseMostRoute(manualGuid = guid) }

    /** Browsing the other route type never silently changes the active VPN. */
    private fun showMostDirectRoutes(enabled: Boolean) {
        if (uiState.value.routeBusy) return
        val groupId = uiState.value.selectedGroupId
        mostRouteJob?.cancel()
        val change = ++mostRouteChange
        _uiState.update { it.copy(routeBusy = true) }
        mostRouteJob = viewModelScope.launch(ioDispatcher) {
            try {
                val counts = com.v2ray.ang.core.MostRoutePolicy.countryCounts(dataSource.getMostRouteCandidates(groupId), enabled)
                val countries = com.v2ray.ang.core.MostRoutePolicy.countries.mapNotNull { code -> counts[code]?.let { MostCountryUiModel(code, it) } }
                ensureActive()
                dataSource.setMostDirectRoutes(enabled)
                _uiState.update { it.copy(directRoutes = enabled,
                    routeCountries = if (it.selectedGroupId == groupId) countries else emptyList()) }
            } catch (cancelled: CancellationException) { throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "MOST route filter failed: group=$groupId", error)
                toastError(R.string.most_route_start_failed)
            } finally {
                if (mostRouteChange == change) _uiState.update { it.copy(routeBusy = false) }
            }
        }
    }

    private fun chooseMostRoute(country: String? = null, manualGuid: String? = null) {
        mostRouteJob?.cancel()
        val change = ++mostRouteChange
        val groupId = uiState.value.selectedGroupId
        val direct = uiState.value.directRoutes
        _uiState.update { it.copy(routeBusy = true, connectionFailure = null) }
        mostRouteJob = viewModelScope.launch(ioDispatcher) {
            try {
                val request = com.v2ray.ang.core.MostRouteSelection(enabled = country != null,
                    country = country.orEmpty(), groupId = groupId, requestId = java.util.UUID.randomUUID().toString(), directOnly = direct)
                val target = if (manualGuid != null) {
                    if (dataSource.decodeServerConfig(manualGuid) == null) null else manualGuid
                } else com.v2ray.ang.core.MostRoutePolicy.choose(request,
                    dataSource.getMostRouteCandidates(groupId), preferred = dataSource.getMostLastRoute(request))
                if (target == null) {
                    _uiState.update { it.copy(connectionFailure = R.string.most_route_none) }
                    toastError(R.string.most_route_none)
                    return@launch
                }
                val selected = request.copy(preferredGuid = target)
                dataSource.setMostRouteSelection(selected)
                _uiState.update { it.copy(mostRoute = selected, selectedGuid = target, health = null) }
                selectedProfileRefresh.update { it + 1 }
                dataSource.sendMsg2Service(AppConfig.MSG_MOST_ROUTE_CHANGED, selected.requestId)
            } catch (cancelled: CancellationException) { throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "MOST route selection failed: group=$groupId", error)
                _uiState.update { it.copy(connectionFailure = R.string.most_route_start_failed) }
                toastError(R.string.most_route_start_failed)
            } finally {
                if (mostRouteChange == change) _uiState.update { it.copy(routeBusy = false) }
            }
        }
    }

    fun refreshSelectedGuid() {
        _uiState.update { it.copy(selectedGuid = dataSource.getSelectServer()) }
        selectedProfileRefresh.update { it + 1 }
    }

    fun removeServerAndRefresh(guid: String) {
        if (guid == uiState.value.selectedGuid) {
            toast(R.string.toast_action_not_allowed)
            return
        }
        viewModelScope.launch(ioDispatcher) {
            dataSource.removeServer(guid)
            cacheMutex.withLock { groupDataCache.clear() }
            setupGroupTab(forceRefresh = true).join()
        }
    }

    fun moveServer(groupId: String, fromPosition: Int, toPosition: Int) {
        val groupState = mutableServerGroupState(groupId).value
        val servers = groupState.servers.toMutableList()
        if (!servers.moveItem(fromPosition, toPosition)) return
        val rows = groupState.rows.toMutableList()
        rows.moveItem(fromPosition, toPosition)
        val guids = servers.map { it.guid }
        mutableServerGroupState(groupId).value = ServerGroupUiState(servers, rows)
        // A drag emits several moves; serialize writes so an older order cannot overwrite a newer one.
        val previousPersistenceJob = serverOrderPersistenceJobs[groupId]
        serverOrderPersistenceJobs[groupId] = viewModelScope.launch(ioDispatcher) {
            previousPersistenceJob?.join()
            dataSource.encodeServerList(guids, groupId)
            cacheMutex.withLock { groupDataCache[groupId] = servers }
        }
    }

    // ---------- Testing ----------
    private fun checkCountry(country: String) {
        val state = _uiState.value
        if (state.countryCheck != null || state.isTesting || state.routeBusy) return
        val requestId = java.util.UUID.randomUUID().toString()
        val selection = com.v2ray.ang.core.MostRouteSelection(
            enabled = true, country = country, groupId = state.selectedGroupId, directOnly = state.directRoutes,
        )
        _uiState.update { it.copy(countryCheck = CountryCheck(requestId, country)) }
        viewModelScope.launch {
            val rows = try {
                withContext(ioDispatcher) {
                    com.v2ray.ang.core.MostRoutePolicy.eligible(selection, dataSource.getMostRouteCandidates(selection.groupId))
                        .mapNotNull { candidate ->
                            val profile = dataSource.decodeServerConfig(candidate.guid) ?: return@mapNotNull null
                            CountryCheckRow(candidate.guid, profile.remarks, candidate.network)
                        }
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (error: Exception) {
                LogUtil.e(AppConfig.TAG, "MOST country check could not load profiles", error)
                finishCountryCheck(requestId)
                return@launch
            }
            val check = _uiState.value.countryCheck?.takeIf { it.requestId == requestId && it.running } ?: return@launch
            _uiState.update { it.copy(countryCheck = check.copy(rows = rows, running = rows.isNotEmpty())) }
            if (rows.isNotEmpty()) {
                dataSource.sendMsg2TestService(
                    TestServiceMessage(
                        key = AppConfig.MSG_MEASURE_CONFIG_START,
                        serverGuids = rows.map { it.guid },
                        countryCheck = true,
                    ),
                    requestId,
                )
            }
        }
    }

    private fun finishCountryCheck(requestId: String): Boolean {
        val check = _uiState.value.countryCheck?.takeIf { it.requestId == requestId } ?: return false
        _uiState.update { it.copy(countryCheck = check.copy(running = false)) }
        return true
    }

    private fun dismissCountryCheck() {
        val check = _uiState.value.countryCheck ?: return
        _uiState.update { it.copy(countryCheck = null) }
        if (check.running && check.rows.isNotEmpty()) dataSource.cancelAllPing()
    }

    fun cancelAllPing() {
        bulkTestJob?.cancel()
        bulkTestJob = null
        testRequests.cancelBulk()
        testRequests.invalidateCurrent()
        cancelPendingTestResults()
        resetTestStatus()
        dataSource.cancelAllPing()
    }

    private fun resetTestStatus() {
        _uiState.update {
            it.copy(
                isTesting = testRequests.isTesting,
                status = if (testRequests.isTesting) MainStatus.Testing
                else if (it.isRunning) MainStatus.Connected else MainStatus.Disconnected
            )
        }
    }

    fun testAllRealPing(onlyTcp: Boolean = false) {
        if (_uiState.value.countryCheck?.running == true) return
        cancelAllPing()
        val groupId = uiState.value.selectedGroupId
        val servers = currentServers()
        if (servers.isEmpty()) {
            return
        }
        val serverGuids = servers.map { it.guid }
        mutableServerGroupState(groupId).update { current ->
            current.copy(
                servers = current.servers.map { server ->
                    if (server.testDelayMillis == 0L) server
                    else server.copy(testDelayMillis = 0L)
                },
                rows = current.rows.map { row ->
                    if (row.testDelayMillis == 0L) row
                    else row.copy(testDelayMillis = 0L)
                }
            )
        }
        val request = testRequests.beginBulk(groupId)
        val message = TestServiceMessage(
            key = AppConfig.MSG_MEASURE_CONFIG_START,
            subscriptionId = groupId,
            serverGuids = if (keywordFilter.isNotEmpty()) serverGuids else emptyList(),
            onlyTcp = onlyTcp
        )
        _uiState.update {
            it.copy(
                isTesting = true,
                status = MainStatus.Testing
            )
        }
        bulkTestJob = viewModelScope.launch {
            withContext(ioDispatcher) {
                dataSource.clearAllTestDelayResults(serverGuids)
                val resetGuids = serverGuids.toHashSet()
                cacheMutex.withLock {
                    groupDataCache[groupId]?.let { cached ->
                        groupDataCache[groupId] = cached.map { server ->
                            if (server.guid !in resetGuids || server.testDelayMillis == 0L) server
                            else server.copy(testDelayMillis = 0L)
                        }
                    }
                }
            }
            dataSource.sendMsg2TestService(message, request.id)
        }
    }

    private fun cancelPendingTestResults() {
        testResultFlushJob?.cancel()
        testResultFlushJob = null
        pendingTestResults.clear()
    }

    fun testCurrentServerRealPing() {
        if (!uiState.value.isRunning || _uiState.value.countryCheck?.running == true) return
        val requestId = testRequests.beginCurrent()
        _uiState.update { it.copy(isTesting = true, status = MainStatus.Testing) }
        dataSource.testCurrentServerRealPing(requestId)
    }

    private fun onTestsFinished(requestId: String) {
        if (testRequests.completeBulk(requestId) == null) return
        resetTestStatus()
        viewModelScope.launch(ioDispatcher) {
            cacheMutex.withLock { groupDataCache.clear() }
            reloadAllGroups(_uiState.value.groups.map { it.id })
        }
    }

    fun triggerLocateSelectedServer() {
        val selected = dataSource.getSelectServer() ?: return
        val profile = dataSource.decodeServerConfig(selected) ?: return
        val groupId = profile.subscriptionId
        if (_uiState.value.groups.none { it.id == groupId }) return
        viewModelScope.launch(ioDispatcher) {
            updateGroupUi(groupId, loadGroup(groupId))
            if (_uiState.value.selectedGroupId != groupId) {
                dataSource.setSelectedSubscriptionId(groupId)
            }
            val target = LocateTarget(groupId, selected)
            _uiState.update {
                it.copy(selectedGroupId = groupId, locateTarget = target)
            }
        }
    }

    private fun consumeLocateTarget() {
        _uiState.update { it.copy(locateTarget = null) }
    }

    // ---------- Running state ----------
    private fun updateRunningState(running: Boolean, clearTestingText: Boolean = true) {
        if (!running || clearTestingText) testRequests.invalidateCurrent()
        _uiState.update { state ->
            state.copy(
                isRunning = running,
                connectionFailure = if (running) null else state.connectionFailure,
                health = if (!running || !state.isRunning) null else state.health,
                isTesting = testRequests.isTesting,
                status = if (!clearTestingText && state.isRunning == running) state.status
                else if (running) MainStatus.Connected else MainStatus.Disconnected
            )
        }
    }

    override fun onCleared() {
        setupGroupJob?.cancel()
        preloadJob?.cancel()
        selectedGroupLoadJob?.cancel()
        reloadJob?.cancel()
        filterJob?.cancel()
        cancelAllPing()
        dataSource.close()
        super.onCleared()
    }

    // ---------- Factory ----------
    class Factory(private val application: Application, private val dataSource: MainDataSource) : ViewModelProvider.Factory {
        @Suppress("UNCHECKED_CAST")
        override fun <T : ViewModel> create(modelClass: Class<T>): T {
            if (modelClass.isAssignableFrom(MainViewModel::class.java)) {
                return MainViewModel(application, dataSource) as T
            }
            throw IllegalArgumentException("Unknown ViewModel class")
        }
    }

    private companion object {
        const val TEST_RESULT_FLUSH_INTERVAL_MS = 500L
    }
}
