const tenancyProtocolVersion = "2";
const retiredTenancyProtocolVersions = ["1"];
const defaultWorkspaceId = "active";
const leaderHeartbeatMilliseconds = 750;
const leaderStaleMilliseconds = 3000;
const relayRetryMilliseconds = 500;
const relayAcknowledgementTimeoutMilliseconds = 2000;
const completedRequestRetentionMilliseconds = 30000;
const maximumRememberedRequests = 128;
// Physical Worker supervision. These are built-in recovery defaults, not settings.
const workerStartupTimeoutMilliseconds = 45000;
const workerStartupAttempts = 3;
const workerRestartBackoffMilliseconds = [1000, 4000];
const workerHealthIntervalMilliseconds = 5000;
const workerUnresponsiveMilliseconds = 60000;
// Measured from the command's last progress, not its start: long analyses that keep
// reporting (rate-limited Universalis fetches, big route searches) are never stalls.
const workerStalledCommandMilliseconds = 120000;
const leaseCooldownMilliseconds = 30000;
const followerDistrustMilliseconds = 10000;
const faultInjectionStorageKey = "craft-architect-engine-fault";
// Survives controller replacement in this tab so a restart loop stays bounded.
const supervisorStates = new Map();

export function createEngineWorker(
    workerUrl = "engine-worker.js?v=4",
    workspaceId = defaultWorkspaceId,
    faultMode = null) {
    const normalizedWorkspaceId = normalizeWorkspaceId(workspaceId);
    const resolvedWorkerUrl = new URL(workerUrl, document.baseURI);
    resolvedWorkerUrl.searchParams.set("workspace", normalizedWorkspaceId);
    if (typeof faultMode === "string" && faultMode.length > 0) {
        resolvedWorkerUrl.searchParams.set("fault", faultMode);
    }
    const worker = new Worker(resolvedWorkerUrl, {
        type: "module",
        name: `craft-architect-engine-${normalizedWorkspaceId}`
    });
    return {
        worker,
        send(message) {
            worker.postMessage(message);
        },
        subscribe(handler) {
            if (typeof handler !== "function") {
                throw new TypeError("A worker message handler is required.");
            }
            const listener = event => handler(event.data);
            worker.addEventListener("message", listener);
            return () => worker.removeEventListener("message", listener);
        },
        ping(generation) {
            if (!Number.isSafeInteger(generation) || generation <= 0) {
                throw new RangeError("A positive worker generation is required.");
            }
            worker.postMessage({
                protocolVersion: "4",
                kind: "ping",
                generation,
                executionId: null,
                transactionId: null,
                payload: null
            });
        },
        terminate() {
            worker.terminate();
        }
    };
}

export function createEngineWorkerController(
    callback,
    workerUrl = "engine-worker.js?v=4",
    workspaceId = defaultWorkspaceId,
    requestFreshAuthority = false)
{
    if (!callback || typeof callback.invokeMethodAsync !== "function") {
        throw new TypeError("A .NET Worker callback is required.");
    }
    if (!globalThis.navigator?.locks ||
        typeof globalThis.BroadcastChannel !== "function" ||
        typeof globalThis.crypto?.randomUUID !== "function") {
        throw new Error(
            "Multi-tab Worker authority requires Web Locks, BroadcastChannel, and crypto.randomUUID.");
    }

    const normalizedWorkspaceId = normalizeWorkspaceId(workspaceId);
    const clientId = crypto.randomUUID();
    const lockName = `craft-architect-engine:${normalizedWorkspaceId}`;
    const channelName = `${lockName}:coordination-v${tenancyProtocolVersion}`;
    const channel = new BroadcastChannel(channelName);
    const pendingPingGenerations = new Set();
    const pendingRemotePings = new Map();
    const pendingRelays = new Map();
    const requestOwners = new Map();
    const rememberedRequests = new Map();
    let disposed = false;
    let leaseRequestActive = false;
    let releaseLease = null;
    let localLeaderEpoch = null;
    let observedLeaderEpoch = null;
    let observedLeaderAt = 0;
    let physicalWorkerGeneration = 0;
    let physicalWorkerCapability = null;
    let workerController = null;
    let unsubscribeWorker = null;
    let reportWorkerError = null;
    let heartbeatTimer = null;
    let retryTimer = null;
    let leaseStealActive = false;
    // Leader-side supervision of the physical Worker.
    const supervisor = getSupervisorState(normalizedWorkspaceId);
    let physicalWorkerState = "stopped";
    let startupTimer = null;
    let respawnTimer = null;
    let healthTimer = null;
    let healthNonce = 0;
    let healthOutstanding = null;
    // Follower-side view of the leader's Worker health.
    let leaderUnhealthySince = 0;

    channel.addEventListener("message", receiveCoordinationMessage);
    window.addEventListener("pagehide", disposeForPageExit);
    window.addEventListener("pageshow", resumeFromPageCache);
    retryTimer = window.setInterval(runFollowerMaintenance, relayRetryMilliseconds);
    retireLegacyAuthorities(normalizedWorkspaceId, clientId);
    if (requestFreshAuthority === true) {
        postCoordination({ type: "authority-restart-request" });
    }
    requestLease();

    function postCoordination(message) {
        if (disposed) return;
        channel.postMessage({
            tenancyProtocolVersion,
            workspaceId: normalizedWorkspaceId,
            fromClientId: clientId,
            ...message
        });
    }

    function receiveCoordinationMessage(event) {
        if (disposed) return;
        const message = event.data;
        if (message?.tenancyProtocolVersion !== tenancyProtocolVersion ||
            message.workspaceId !== normalizedWorkspaceId ||
            message.fromClientId === clientId) {
            return;
        }

        switch (message.type) {
            case "leader-heartbeat":
                observeLeader(message.leaderEpoch);
                judgeLeaderHealth(message);
                break;
            case "ping-request":
                if (holdsLease()) {
                    answerPing(message.fromClientId, message.generation);
                }
                break;
            case "command-request":
                if (isLeader()) {
                    acceptRelayedCommand(message);
                }
                break;
            case "authority-restart-request":
                if (holdsLease()) {
                    retirePhysicalAuthority();
                }
                break;
            case "engine-event":
                dispatchEngineEventToDotNet(message.event);
                break;
            case "inject-fault-request":
                if (isLeader()) {
                    injectLiveFault(message.mode);
                }
                break;
            case "command-accepted":
                if (message.targetClientId === clientId) {
                    acknowledgeRelayedCommand(message);
                }
                break;
            case "worker-message":
                if (message.targetClientId === clientId) {
                    receiveTargetedWorkerMessage(message);
                }
                break;
            case "session-projection":
                if (message.originClientId !== clientId) {
                    dispatchToDotNet(message.message);
                }
                break;
            case "worker-error":
                if (message.targetClientId === clientId || message.targetClientId === "*") {
                    callback.invokeMethodAsync(
                        "ReceiveError",
                        message.errorKind,
                        message.errorMessage).catch(() => {});
                }
                break;
        }
    }

    function observeLeader(leaderEpoch) {
        if (typeof leaderEpoch !== "string" || leaderEpoch.length === 0) {
            return;
        }
        const changed = observedLeaderEpoch !== leaderEpoch;
        observedLeaderEpoch = leaderEpoch;
        observedLeaderAt = Date.now();
        if (!changed) return;

        for (const relay of pendingRelays.values()) {
            relay.acceptedEpoch = null;
            relay.lastSentAt = 0;
        }
        resendPendingPings();
        resendPendingRelays();
    }

    function runFollowerMaintenance() {
        if (disposed) return;
        forgetExpiredRequests();
        if (isLeader()) return;

        if (observedLeaderAt > 0 &&
            Date.now() - observedLeaderAt > leaderStaleMilliseconds) {
            observedLeaderEpoch = null;
            observedLeaderAt = 0;
            for (const relay of pendingRelays.values()) {
                relay.acceptedEpoch = null;
            }
        }
        requestLease();
        resendPendingPings();
        resendPendingRelays();
    }

    function requestLease() {
        if (disposed || leaseRequestActive || leaseStealActive || holdsLease()) return;
        // A tab whose Worker exhausted its startup attempts steps aside so
        // another tab can try; it competes again once the cooldown ends.
        if (Date.now() < supervisor.leaseCooldownUntil) return;
        leaseRequestActive = true;
        navigator.locks.request(
            lockName,
            { mode: "exclusive", ifAvailable: true },
            async lock => {
                if (!lock || disposed) return;
                await holdLeaderLease();
            })
            .catch(handleLeaseRequestFailure)
            .finally(() => {
                leaseRequestActive = false;
            });
    }

    // Takes the engine lease from a leader whose Worker is unhealthy (or on a
    // manual restart). The previous holder's request rejects with AbortError.
    function stealLease(reason) {
        if (disposed || leaseStealActive || holdsLease()) return;
        leaseStealActive = true;
        console.warn(`[EngineWorker] Taking over the engine lease: ${reason}`);
        navigator.locks.request(
            lockName,
            { mode: "exclusive", steal: true },
            async lock => {
                if (!lock || disposed) return;
                await holdLeaderLease();
            })
            .catch(handleLeaseRequestFailure)
            .finally(() => {
                leaseStealActive = false;
            });
    }

    function handleLeaseRequestFailure(error) {
        if (error?.name === "AbortError") {
            // Another tab stole the lease: this tab's Worker no longer owns the
            // engine. Fail its in-flight commands instead of letting them hang.
            if (holdsLease()) {
                failInFlightCommands(
                    "engine-restarted",
                    "Calculation engine restarted: another tab took over the engine.");
                retirePhysicalAuthority();
            }
            return;
        }
        reportCoordinationError("lease-error", error);
    }

    async function holdLeaderLease() {
        localLeaderEpoch = crypto.randomUUID();
        observedLeaderEpoch = localLeaderEpoch;
        observedLeaderAt = Date.now();
        leaderUnhealthySince = 0;
        heartbeatTimer = window.setInterval(
            announceLeadership,
            leaderHeartbeatMilliseconds);
        healthTimer = window.setInterval(
            runWorkerHealthCheck,
            workerHealthIntervalMilliseconds);
        spawnPhysicalWorker();
        announceLeadership();

        await new Promise(resolve => {
            releaseLease = resolve;
        });
        releaseLease = null;
        stopPhysicalWorker();
        localLeaderEpoch = null;
    }

    function spawnPhysicalWorker() {
        respawnTimer = null;
        if (disposed || !holdsLease() || workerController) return;
        physicalWorkerGeneration++;
        physicalWorkerCapability = null;
        physicalWorkerState = "starting";
        healthOutstanding = null;
        const generation = physicalWorkerGeneration;

        workerController = createEngineWorker(
            workerUrl,
            normalizedWorkspaceId,
            consumeScheduledFault(normalizedWorkspaceId));
        unsubscribeWorker = workerController.subscribe(routePhysicalWorkerMessage);
        reportWorkerError = event => {
            const message = event?.message ?? "The Worker emitted an unstructured error.";
            if (physicalWorkerState === "starting") {
                handleWorkerFailure({
                    code: "engine-startup-failed",
                    reason: `the Worker script failed to load (${event.type}: ${message})`,
                    threshold: "Worker script error during startup"
                });
                return;
            }
            callback.invokeMethodAsync("ReceiveError", event.type, message).catch(() => {});
            postCoordination({
                type: "worker-error",
                targetClientId: "*",
                errorKind: event.type,
                errorMessage: message
            });
        };
        workerController.worker.addEventListener("error", reportWorkerError);
        workerController.worker.addEventListener("messageerror", reportWorkerError);
        startupTimer = window.setTimeout(() => {
            startupTimer = null;
            if (physicalWorkerState !== "starting" || generation !== physicalWorkerGeneration) return;
            handleWorkerFailure({
                code: "engine-startup-timeout",
                reason: `the Worker did not report a managed runtime within ${seconds(workerStartupTimeoutMilliseconds)}`,
                threshold: `startup timeout ${seconds(workerStartupTimeoutMilliseconds)}`
            });
        }, workerStartupTimeoutMilliseconds);
        workerController.ping(generation);
        // Commands this tab issued while no Worker existed were posted to the
        // channel with no leader to accept them; hand them to the new Worker.
        for (const relay of pendingRelays.values()) {
            if (relay.acceptedEpoch !== localLeaderEpoch) {
                sendRelay(relay);
            }
        }
    }

    function announceLeadership() {
        if (!holdsLease()) return;
        observedLeaderAt = Date.now();
        postCoordination({
            type: "leader-heartbeat",
            leaderEpoch: localLeaderEpoch,
            workerHealth: describeWorkerHealth(),
            lastFailureCode: supervisor.lastFailure?.code ?? null
        });
    }

    function describeWorkerHealth() {
        if (physicalWorkerState === "ready" &&
            healthOutstanding &&
            Date.now() - healthOutstanding.sentAt >= workerUnresponsiveMilliseconds &&
            requestOwners.size > 0) {
            return "unresponsive";
        }
        return physicalWorkerState;
    }

    function judgeLeaderHealth(message) {
        if (holdsLease()) return;
        const unhealthy = message.workerHealth === "unresponsive" ||
            message.workerHealth === "failed";
        if (!unhealthy) {
            leaderUnhealthySince = 0;
            return;
        }
        const now = Date.now();
        if (leaderUnhealthySince === 0) {
            leaderUnhealthySince = now;
            return;
        }
        if (now - leaderUnhealthySince >= followerDistrustMilliseconds) {
            leaderUnhealthySince = 0;
            stealLease(
                `the leader has reported its Worker ${message.workerHealth} for ` +
                `${seconds(followerDistrustMilliseconds)}`);
        }
    }

    function runWorkerHealthCheck() {
        if (disposed || !isLeader() || physicalWorkerState !== "ready") return;
        const now = Date.now();
        if (healthOutstanding) {
            const waited = now - healthOutstanding.sentAt;
            if (waited >= workerUnresponsiveMilliseconds && requestOwners.size > 0) {
                handleWorkerFailure({
                    code: "engine-unresponsive",
                    reason: `the Worker did not answer a health check for ${seconds(waited)} ` +
                        `with ${requestOwners.size} command(s) pending`,
                    threshold: `no health reply within ${seconds(workerUnresponsiveMilliseconds)}`
                });
            }
            return;
        }
        healthOutstanding = { nonce: ++healthNonce, sentAt: now };
        workerController.send({
            protocolVersion: "4",
            kind: "health",
            generation: physicalWorkerGeneration,
            nonce: healthOutstanding.nonce,
            executionId: null,
            transactionId: null,
            payload: null
        });
    }

    function receiveWorkerHealth(identity) {
        const health = identity.payload ?? {};
        if (identity.generation !== physicalWorkerGeneration ||
            healthOutstanding?.nonce !== health.nonce) {
            return;
        }
        healthOutstanding = null;
        if (health.ok !== true) {
            handleWorkerFailure({
                code: "engine-runtime-failed",
                reason: `the managed runtime failed its health check (${health.error ?? "no detail"})`,
                threshold: "managed runtime health check failed"
            });
            return;
        }
        if (health.sessionFaulted === true) {
            handleWorkerFailure({
                code: "engine-session-faulted",
                reason: `a failed plan write left the Worker session unusable (${health.sessionFault ?? "no detail"})`,
                threshold: "session faulted after a failed durable write"
            });
            return;
        }
        if (Number.isFinite(health.oldestCommandSilentMilliseconds) &&
            health.oldestCommandSilentMilliseconds >= workerStalledCommandMilliseconds) {
            handleWorkerFailure({
                code: "engine-command-stalled",
                reason: `${health.oldestCommandKind ?? "a command"} has reported no progress for ` +
                    `${seconds(health.oldestCommandSilentMilliseconds)} ` +
                    `(running ${seconds(health.oldestCommandAgeMilliseconds)}) while the Worker was otherwise idle`,
                threshold: `no command progress for ${seconds(workerStalledCommandMilliseconds)}`
            });
        }
    }

    // One recovery path for every physical Worker failure: record it, fail the
    // commands it held, replace the Worker with bounded backoff, and step aside
    // when startup keeps failing so another tab can take the lease.
    function handleWorkerFailure(failure, options = {}) {
        if (disposed || !holdsLease() || (!workerController && options.manual !== true)) return;
        const startupFailure = options.manual !== true && physicalWorkerState === "starting";
        if (startupFailure) {
            supervisor.consecutiveStartupFailures++;
        } else {
            supervisor.consecutiveStartupFailures = 0;
        }
        const attempt = Math.max(1, supervisor.consecutiveStartupFailures);
        const exhausted = startupFailure &&
            supervisor.consecutiveStartupFailures >= workerStartupAttempts;
        const record = {
            code: exhausted ? "engine-startup-exhausted" : failure.code,
            cause: failure.code,
            reason: failure.reason,
            threshold: exhausted
                ? `${workerStartupAttempts} consecutive startup failures (last: ${failure.threshold})`
                : failure.threshold,
            attempt,
            maxAttempts: workerStartupAttempts,
            outcome: exhausted ? "lease-released" : "restarting",
            occurredAtUtc: new Date().toISOString(),
            workspaceId: normalizedWorkspaceId,
            workerGeneration: physicalWorkerGeneration,
            pendingCommands: requestOwners.size
        };
        record.message = describeEngineFailure(record);
        supervisor.lastFailure = record;
        console.warn(`[EngineWorker] ${record.message}`, record);

        failInFlightCommands(
            exhausted ? "engine-unavailable" : "engine-restarted",
            record.message,
            record);
        teardownPhysicalWorker();
        publishEngineEvent({ kind: exhausted ? "failed" : "restarting", ...record });

        if (exhausted) {
            physicalWorkerState = "failed";
            announceLeadership();
            supervisor.consecutiveStartupFailures = 0;
            supervisor.leaseCooldownUntil = Date.now() + leaseCooldownMilliseconds;
            retirePhysicalAuthority();
            return;
        }
        physicalWorkerState = "restarting";
        const delay = startupFailure
            ? workerRestartBackoffMilliseconds[
                Math.min(attempt - 1, workerRestartBackoffMilliseconds.length - 1)]
            : 0;
        respawnTimer = window.setTimeout(spawnPhysicalWorker, delay);
    }

    function failInFlightCommands(code, message, failure = null) {
        for (const [key, owner] of requestOwners) {
            const terminal = {
                protocolVersion: "4",
                kind: "protocol-error",
                generation: owner.logicalGeneration,
                executionId: owner.executionId,
                transactionId: owner.transactionId,
                payload: {
                    code,
                    message,
                    threshold: failure?.threshold ?? null,
                    cause: failure?.cause ?? null
                }
            };
            const remembered = rememberedRequests.get(owner.requestId);
            if (remembered) {
                remembered.terminalMessage = terminal;
                remembered.completedAt = Date.now();
            }
            requestOwners.delete(key);
            sendWorkerMessage(owner.clientId, owner.requestId, terminal);
        }
    }

    function publishEngineEvent(event) {
        dispatchEngineEventToDotNet(event);
        postCoordination({ type: "engine-event", event });
    }

    function dispatchEngineEventToDotNet(event) {
        if (!event || typeof event.kind !== "string") return;
        callback.invokeMethodAsync("ReceiveEngineEvent", event).catch(() => {});
    }

    function restartEngine(reason) {
        if (disposed) return;
        supervisor.leaseCooldownUntil = 0;
        supervisor.consecutiveStartupFailures = 0;
        if (holdsLease()) {
            if (respawnTimer !== null) {
                window.clearTimeout(respawnTimer);
                respawnTimer = null;
            }
            if (!workerController) {
                spawnPhysicalWorker();
                return;
            }
            handleWorkerFailure({
                code: "engine-restarted-manually",
                reason: reason || "Restart engine was requested",
                threshold: "manual restart"
            }, { manual: true });
            return;
        }
        if (observedLeaderEpoch !== null) {
            stealLease(reason || "Restart engine was requested");
        } else {
            requestLease();
        }
    }

    function injectLiveFault(mode) {
        if (mode !== "stall" || !workerController) return;
        workerController.send({ kind: "inject-fault", mode });
    }

    function teardownPhysicalWorker() {
        if (startupTimer !== null) {
            window.clearTimeout(startupTimer);
            startupTimer = null;
        }
        healthOutstanding = null;
        if (workerController) {
            if (reportWorkerError) {
                workerController.worker.removeEventListener("error", reportWorkerError);
                workerController.worker.removeEventListener("messageerror", reportWorkerError);
            }
            unsubscribeWorker?.();
            workerController.terminate();
        }
        workerController = null;
        unsubscribeWorker = null;
        reportWorkerError = null;
        physicalWorkerCapability = null;
    }

    function stopPhysicalWorker() {
        if (heartbeatTimer !== null) {
            window.clearInterval(heartbeatTimer);
            heartbeatTimer = null;
        }
        if (healthTimer !== null) {
            window.clearInterval(healthTimer);
            healthTimer = null;
        }
        if (respawnTimer !== null) {
            window.clearTimeout(respawnTimer);
            respawnTimer = null;
        }
        teardownPhysicalWorker();
        physicalWorkerState = "stopped";
        pendingRemotePings.clear();
        requestOwners.clear();
    }

    function retirePhysicalAuthority() {
        if (!holdsLease()) return;
        const release = releaseLease;
        localLeaderEpoch = null;
        stopPhysicalWorker();
        release?.();
    }

    function holdsLease() {
        return localLeaderEpoch !== null;
    }

    function isLeader() {
        return localLeaderEpoch !== null && workerController !== null;
    }

    function requestPing(generation) {
        if (!Number.isSafeInteger(generation) || generation <= 0) {
            throw new RangeError("A positive worker generation is required.");
        }
        pendingPingGenerations.add(generation);
        if (isLeader()) {
            answerPing(clientId, generation);
        } else {
            postCoordination({ type: "ping-request", generation });
        }
    }

    function resendPendingPings() {
        if (isLeader()) {
            for (const generation of pendingPingGenerations) {
                answerPing(clientId, generation);
            }
            return;
        }
        for (const generation of pendingPingGenerations) {
            postCoordination({ type: "ping-request", generation });
        }
    }

    function answerPing(targetClientId, generation) {
        if (!Number.isSafeInteger(generation) || generation <= 0) return;
        if (!physicalWorkerCapability) {
            let generations = pendingRemotePings.get(targetClientId);
            if (!generations) {
                generations = new Set();
                pendingRemotePings.set(targetClientId, generations);
            }
            generations.add(generation);
            return;
        }

        const capability = {
            ...physicalWorkerCapability,
            generation,
            payload: {
                ...physicalWorkerCapability.payload,
                generation
            }
        };
        deliverToClient(targetClientId, capability);
    }

    function sendJson(messageJson, generation, kind) {
        if (disposed) throw new Error("The Worker controller is disposed.");
        if (typeof messageJson !== "string" || messageJson.length === 0 ||
            !Number.isSafeInteger(generation) || generation <= 0 ||
            (kind !== "execute" && kind !== "cancel" && kind !== "session-command")) {
            throw new TypeError("A valid managed Worker JSON message is required.");
        }
        const identity = JSON.parse(messageJson);
        if (identity?.protocolVersion !== "4" ||
            identity?.generation !== generation ||
            typeof identity?.executionId !== "string" ||
            typeof identity?.transactionId !== "string" ||
            identity?.kind !== kind) {
            throw new TypeError("Managed Worker JSON identity is invalid.");
        }

        const requestId = crypto.randomUUID();
        const relay = {
            requestId,
            messageJson,
            generation,
            kind,
            acceptedEpoch: null,
            lastSentAt: 0,
            expectsTerminal: kind !== "cancel"
        };
        pendingRelays.set(requestId, relay);
        sendRelay(relay);
    }

    function sendRelay(relay) {
        relay.lastSentAt = Date.now();
        const message = {
            type: "command-request",
            requestId: relay.requestId,
            targetLeaderEpoch: observedLeaderEpoch,
            messageJson: relay.messageJson,
            logicalGeneration: relay.generation,
            messageKind: relay.kind
        };
        if (isLeader()) {
            acceptRelayedCommand({
                ...message,
                fromClientId: clientId
            });
        } else {
            postCoordination(message);
        }
    }

    function resendPendingRelays() {
        const now = Date.now();
        for (const relay of pendingRelays.values()) {
            const acceptedByCurrentLeader =
                observedLeaderEpoch !== null &&
                relay.acceptedEpoch === observedLeaderEpoch;
            if (!acceptedByCurrentLeader &&
                now - relay.lastSentAt >= relayAcknowledgementTimeoutMilliseconds) {
                sendRelay(relay);
            }
        }
    }

    function acceptRelayedCommand(message) {
        if (!isLeader() ||
            typeof message.requestId !== "string" ||
            typeof message.messageJson !== "string" ||
            !Number.isSafeInteger(message.logicalGeneration) ||
            !["execute", "cancel", "session-command"].includes(message.messageKind)) {
            return;
        }

        acknowledgeClient(message.fromClientId, message.requestId);
        const remembered = rememberedRequests.get(message.requestId);
        if (remembered) {
            if (remembered.terminalMessage) {
                sendWorkerMessage(
                    message.fromClientId,
                    message.requestId,
                    remembered.terminalMessage);
            }
            return;
        }

        const identity = JSON.parse(message.messageJson);
        const key = commandIdentityKey(identity);
        const existingOwner = requestOwners.get(key);
        if (!existingOwner || message.messageKind !== "cancel") {
            requestOwners.set(key, {
                clientId: message.fromClientId,
                logicalGeneration: message.logicalGeneration,
                requestId: message.requestId,
                executionId: identity.executionId,
                transactionId: identity.transactionId
            });
        }
        rememberRequest(message.requestId, {
            acceptedAt: Date.now(),
            terminalMessage: null
        });

        const physicalIdentity = {
            ...identity,
            generation: physicalWorkerGeneration
        };
        workerController.send({
            kind: "managed-json",
            messageJson: JSON.stringify(physicalIdentity),
            generation: physicalWorkerGeneration,
            messageKind: message.messageKind,
            executionId: physicalIdentity.executionId,
            transactionId: physicalIdentity.transactionId
        });
    }

    function acknowledgeClient(targetClientId, requestId) {
        const message = {
            type: "command-accepted",
            targetClientId,
            requestId,
            leaderEpoch: localLeaderEpoch
        };
        if (targetClientId === clientId) {
            acknowledgeRelayedCommand(message);
        } else {
            postCoordination(message);
        }
    }

    function acknowledgeRelayedCommand(message) {
        const relay = pendingRelays.get(message.requestId);
        if (!relay) return;
        relay.acceptedEpoch = message.leaderEpoch;
        if (!relay.expectsTerminal) {
            pendingRelays.delete(message.requestId);
        }
    }

    function routePhysicalWorkerMessage(message) {
        const identity = extractWorkerIdentity(message);
        if (!identity) return;
        if (identity.kind === "health") {
            receiveWorkerHealth(identity);
            return;
        }
        if (identity.kind === "protocol-error" &&
            identity.payload?.code === "dotnet-host-not-loaded") {
            handleWorkerFailure({
                code: "engine-startup-failed",
                reason: identity.payload?.message ?? "the managed runtime is not loaded",
                threshold: "managed runtime not loaded"
            });
            return;
        }
        if (identity.kind === "capability") {
            if (identity.generation !== physicalWorkerGeneration) return;
            if (identity.payload?.managedRuntimeReady !== true) {
                // Never hand a dead runtime to clients: replace it instead.
                handleWorkerFailure({
                    code: "engine-startup-failed",
                    reason: identity.payload?.managedRuntimeError ??
                        "the managed runtime did not start",
                    threshold: "managed runtime startup failed"
                });
                return;
            }
            if (startupTimer !== null) {
                window.clearTimeout(startupTimer);
                startupTimer = null;
            }
            physicalWorkerState = "ready";
            supervisor.consecutiveStartupFailures = 0;
            // Every tab learns the engine is serving again, including tabs that
            // saw a different tab's Worker fail before this one took the lease.
            publishEngineEvent({
                kind: "ready",
                code: null,
                message: "Calculation engine is ready.",
                occurredAtUtc: new Date().toISOString(),
                workspaceId: normalizedWorkspaceId,
                workerGeneration: physicalWorkerGeneration
            });
            physicalWorkerCapability = identity;
            for (const generation of [...pendingPingGenerations]) {
                answerPing(clientId, generation);
            }
            for (const [targetClientId, generations] of pendingRemotePings) {
                for (const generation of generations) {
                    answerPing(targetClientId, generation);
                }
            }
            pendingRemotePings.clear();
            return;
        }

        const owner = requestOwners.get(commandIdentityKey(identity));
        if (!owner) {
            return;
        }
        const logicalMessage = rewriteWorkerGeneration(
            message,
            owner.logicalGeneration);
        const terminal = isTerminalWorkerMessage(logicalMessage);
        if (terminal) {
            const remembered = rememberedRequests.get(owner.requestId);
            if (remembered) {
                remembered.terminalMessage = logicalMessage;
                remembered.completedAt = Date.now();
            }
            requestOwners.delete(commandIdentityKey(identity));
        }
        sendWorkerMessage(owner.clientId, owner.requestId, logicalMessage);
        if (isAcceptedSessionResult(logicalMessage)) {
            broadcastCompactSessionProjection(owner.clientId, logicalMessage);
        }
    }

    function sendWorkerMessage(targetClientId, requestId, message) {
        if (targetClientId === clientId) {
            receiveTargetedWorkerMessage({ requestId, message });
        } else {
            postCoordination({
                type: "worker-message",
                targetClientId,
                requestId,
                message
            });
        }
    }

    function receiveTargetedWorkerMessage(message) {
        const identity = extractWorkerIdentity(message.message);
        if (identity?.kind === "capability") {
            pendingPingGenerations.delete(identity.generation);
        }
        if (isTerminalWorkerMessage(message.message)) {
            pendingRelays.delete(message.requestId);
        }
        dispatchToDotNet(message.message);
    }

    function deliverToClient(targetClientId, message) {
        if (targetClientId === clientId) {
            pendingPingGenerations.delete(message.generation);
            dispatchToDotNet(message);
            return;
        }
        postCoordination({
            type: "worker-message",
            targetClientId,
            requestId: null,
            message
        });
    }

    function broadcastCompactSessionProjection(originClientId, message) {
        const identity = extractWorkerIdentity(message);
        const result = identity?.payload;
        const publishesShell =
            result?.commandKind === "bootstrap" ||
            result?.commandKind === "replace" ||
            result?.commandKind === "shell" ||
            result?.commandKind?.startsWith("operation-") === true ||
            result?.commandKind?.startsWith("mutate-") === true;
        if (!publishesShell) return;
        const shell = result?.projection?.shell ?? result?.projection ?? null;
        if (!shell ||
            typeof shell.hasSession !== "boolean" ||
            !shell.versions ||
            !Number.isSafeInteger(result?.revision)) {
            return;
        }
        const projectionMessage = {
            protocolVersion: "4",
            kind: "cross-tab-session-projection",
            generation: 0,
            executionId: null,
            transactionId: null,
            payload: {
                workspaceId: normalizedWorkspaceId,
                revision: result.revision,
                commandKind: result.commandKind,
                shell
            }
        };
        if (originClientId !== clientId) {
            dispatchToDotNet(projectionMessage);
        }
        postCoordination({
            type: "session-projection",
            originClientId,
            message: projectionMessage
        });
    }

    function dispatchToDotNet(message) {
        if (message?.kind === "managed-json" && typeof message.messageJson === "string") {
            if (message.messageKind === "progress") {
                window.dispatchEvent(new Event("craft-architect-engine-worker-progress"));
            } else if (message.messageKind === "computation-result") {
                window.dispatchEvent(new Event("craft-architect-engine-worker-complete"));
            }
            callback.invokeMethodAsync("ReceiveMessageJson", message.messageJson).catch(() => {});
            return;
        }
        callback.invokeMethodAsync("ReceiveMessage", message).catch(() => {});
    }

    function rememberRequest(requestId, state) {
        rememberedRequests.set(requestId, state);
        forgetExpiredRequests();
        while (rememberedRequests.size > maximumRememberedRequests) {
            const oldest = rememberedRequests.keys().next().value;
            rememberedRequests.delete(oldest);
        }
    }

    function forgetExpiredRequests() {
        const now = Date.now();
        for (const [requestId, state] of rememberedRequests) {
            if (state.completedAt &&
                now - state.completedAt > completedRequestRetentionMilliseconds) {
                rememberedRequests.delete(requestId);
            }
        }
    }

    function reportCoordinationError(kind, error) {
        if (disposed) return;
        callback.invokeMethodAsync(
            "ReceiveError",
            kind,
            error instanceof Error ? error.message : String(error)).catch(() => {});
    }

    function terminate() {
        if (disposed) return;
        disposed = true;
        if (retryTimer !== null) {
            window.clearInterval(retryTimer);
            retryTimer = null;
        }
        window.removeEventListener("pagehide", disposeForPageExit);
        window.removeEventListener("pageshow", resumeFromPageCache);
        channel.removeEventListener("message", receiveCoordinationMessage);
        channel.close();
        retirePhysicalAuthority();
        pendingPingGenerations.clear();
        pendingRelays.clear();
    }

    function disposeForPageExit(event) {
        if (event?.persisted === true) {
            retirePhysicalAuthority();
            observedLeaderEpoch = null;
            observedLeaderAt = 0;
            return;
        }
        terminate();
    }

    function resumeFromPageCache(event) {
        if (disposed || event?.persisted !== true) return;
        requestLease();
        resendPendingPings();
        resendPendingRelays();
    }

    return {
        ping(generation) {
            if (disposed) throw new Error("The Worker controller is disposed.");
            requestPing(generation);
        },
        sendJson,
        restartEngine,
        injectFault(mode) {
            if (disposed || mode !== "stall") return;
            if (isLeader()) {
                injectLiveFault(mode);
            } else {
                postCoordination({ type: "inject-fault-request", mode });
            }
        },
        getDiagnostics() {
            return {
                leader: holdsLease(),
                workerState: holdsLease() ? describeWorkerHealth() : null,
                physicalWorkerGeneration,
                pendingCommands: requestOwners.size,
                pendingRelays: pendingRelays.size,
                consecutiveStartupFailures: supervisor.consecutiveStartupFailures,
                leaseCooldownRemainingMilliseconds:
                    Math.max(0, supervisor.leaseCooldownUntil - Date.now()),
                lastFailure: supervisor.lastFailure
            };
        },
        terminate,
        dispose: terminate
    };
}

// Developer Mode fault injection: the next `count` physical Workers this tab
// spawns fail managed startup. Kept in sessionStorage so it survives the
// controller replacement a failed startup can cause.
export function scheduleEngineFault(mode, count = 1, workspaceId = defaultWorkspaceId) {
    if (mode !== "startup") {
        throw new TypeError("Only startup faults can be scheduled.");
    }
    const key = `${faultInjectionStorageKey}:${normalizeWorkspaceId(workspaceId)}`;
    try {
        sessionStorage.setItem(key, JSON.stringify({
            mode,
            remaining: Math.max(1, Math.min(10, Math.trunc(count)))
        }));
    } catch {
        // Storage can be unavailable; the fault then simply does not fire.
    }
}

// A manual restart is never gated: clear the cooldown and attempt count even
// when this tab currently has no controller to ask.
export function resetEngineSupervisor(workspaceId = defaultWorkspaceId) {
    const state = getSupervisorState(normalizeWorkspaceId(workspaceId));
    state.leaseCooldownUntil = 0;
    state.consecutiveStartupFailures = 0;
}

function consumeScheduledFault(workspaceId) {
    const key = `${faultInjectionStorageKey}:${workspaceId}`;
    try {
        const scheduled = JSON.parse(sessionStorage.getItem(key) ?? "null");
        if (!scheduled || !(scheduled.remaining > 0)) return null;
        scheduled.remaining--;
        if (scheduled.remaining > 0) {
            sessionStorage.setItem(key, JSON.stringify(scheduled));
        } else {
            sessionStorage.removeItem(key);
        }
        return scheduled.mode;
    } catch {
        return null;
    }
}

function getSupervisorState(workspaceId) {
    let state = supervisorStates.get(workspaceId);
    if (!state) {
        state = {
            consecutiveStartupFailures: 0,
            leaseCooldownUntil: 0,
            lastFailure: null
        };
        supervisorStates.set(workspaceId, state);
    }
    return state;
}

function seconds(milliseconds) {
    return `${Math.round(milliseconds / 1000)} s`;
}

function describeEngineFailure(record) {
    if (record.outcome === "lease-released") {
        return `Calculation engine unavailable: ${record.reason} ` +
            `[${record.threshold}]. Another tab may take over; this tab retries in ` +
            `${seconds(leaseCooldownMilliseconds)}.`;
    }
    const attempt = record.cause === "engine-restarted-manually" || record.attempt <= 1
        ? ""
        : ` (attempt ${record.attempt} of ${record.maxAttempts})`;
    return `Calculation engine restarted${attempt}: ${record.reason} [${record.threshold}].`;
}

function retireLegacyAuthorities(workspaceId, clientId) {
    for (const version of retiredTenancyProtocolVersions) {
        const legacyChannel = new BroadcastChannel(
            `craft-architect-engine:${workspaceId}:coordination-v${version}`);
        legacyChannel.postMessage({
            tenancyProtocolVersion: version,
            workspaceId,
            fromClientId: clientId,
            type: "authority-restart-request"
        });
        window.setTimeout(() => legacyChannel.close(), 0);
    }
}

function normalizeWorkspaceId(workspaceId) {
    const normalized = String(workspaceId ?? "").trim().toLowerCase();
    if (!/^[a-z0-9][a-z0-9._-]{0,63}$/.test(normalized)) {
        throw new TypeError(
            "A workspace id must contain 1-64 lowercase letters, numbers, dots, underscores, or hyphens.");
    }
    return normalized;
}

function extractWorkerIdentity(message) {
    if (message?.kind === "managed-json" && typeof message.messageJson === "string") {
        try {
            return JSON.parse(message.messageJson);
        } catch {
            return null;
        }
    }
    return message && typeof message === "object" ? message : null;
}

function rewriteWorkerGeneration(message, logicalGeneration) {
    if (message?.kind === "managed-json" && typeof message.messageJson === "string") {
        const identity = JSON.parse(message.messageJson);
        return {
            ...message,
            messageJson: JSON.stringify({
                ...identity,
                generation: logicalGeneration
            })
        };
    }
    return {
        ...message,
        generation: logicalGeneration
    };
}

function commandIdentityKey(identity) {
    return `${identity?.executionId ?? ""}:${identity?.transactionId ?? ""}`;
}

function isTerminalWorkerMessage(message) {
    const identity = extractWorkerIdentity(message);
    return identity?.kind === "computation-result" ||
        identity?.kind === "session-result" ||
        identity?.kind === "protocol-error";
}

function isAcceptedSessionResult(message) {
    const identity = extractWorkerIdentity(message);
    return identity?.kind === "session-result" &&
        identity.payload?.accepted === true;
}

export function reportEngineHostFinalized() {
    window.dispatchEvent(new Event("craft-architect-engine-host-finalized"));
}

export function yieldToBrowser() {
    return new Promise(resolve => setTimeout(resolve, 0));
}
