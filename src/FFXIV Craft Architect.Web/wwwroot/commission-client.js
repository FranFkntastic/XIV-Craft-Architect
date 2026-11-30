const PROTOCOL_VERSION = 1;
const ACCESS_STORAGE_PREFIX = "craftArchitect.companyCommission.participant.v1.";
const ACCOUNT_STORAGE_PREFIX = "craftArchitect.companyCommission.discordAccount.v1.";
const SIGN_IN_STORAGE_PREFIX = "craftArchitect.companyCommission.discordSignIn.v1.";
const MEMBERSHIP_INTENT_STORAGE_PREFIX = "craftArchitect.companyCommission.membershipRequest.v1.";
const MEMBERSHIP_STANDINGS = ["none", "pending", "active", "closed"];
export const MEMBERSHIP_REQUEST_NOTE_MAX_LENGTH = 500;
const PUBLIC_ID_PATTERN = /^[A-Za-z0-9_-]{8,128}$/;
const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const DISCORD_USER_ID_PATTERN = /^\d{17,20}$/;
const CAPABILITY_PATTERN = /^[A-Za-z0-9_-]{32,512}$/;
const PROJECTION_TAG_PATTERN = /^[a-f0-9]{64}$/;
const PERSONAL_DATABASE_NAME = "FFXIVCraftArchitect.Personal";
const PERSONAL_SETTINGS_STORE = "settings";
const PROFILE_ACCESS_KEY_SETTING = "profileHost.accessKey";

const enumMaps = {
    viewState: ["Draft", "Published", "Revoked"],
    paymentSchedule: ["Advance", "OnDelivery", "Custom"],
    clearance: ["NotRequired", "Pending", "Satisfied"],
    settlement: ["NotDue", "Pending", "Satisfied"],
    materialResponsibility: ["Crafter", "Provided"],
    status: ["Draft", "ReadyToAssign", "Assigned", "InProgress", "AwaitingDelivery", "Completed", "Canceled", "ResolutionRequired"],
    actorKind: ["Commissioner", "Crafter", "System", "Migration"],
    sourceSurface: ["TradeArchitect", "PublicBrief", "Discord", "HostedMigration", "System"],
    activityKind: [
        "CommissionOpened",
        "ClaimAccepted",
        "ClaimRejected",
        "ClaimReleased",
        "ClaimRecovered",
        "ClaimantCharacterSubmitted",
        "ClaimantCharacterConfirmed",
        "ClaimantCharacterRejected",
        "PaymentPolicyChangeRequested",
        "PaymentPolicyChangeAccepted",
        "PaymentPolicyChangeRefused",
        "TermsAcknowledged",
        "PaymentClearanceRecorded",
        "CompanyMaterialsReady",
        "CompanyMaterialsReceived",
        "WorkClearanceAchieved",
        "ProgressReported",
        "CommentAdded",
        "DeliveryReadinessDeclared",
        "DeliveryReadinessWithdrawn",
        "DeliveryReturnedToWork",
        "DeliveryAccepted",
        "SettlementRecorded",
        "CommissionCanceled",
        "CommissionClosed",
        "CommissionPublicationRevoked",
        "ParticipantRecoveryIssued",
        "ParticipantRecoveryRedeemed",
        "MigratedFromTradeOrder",
        "MigratedTradeOrderHistory",
        "TermsAmended",
        "PaymentSentRecorded",
        "PaymentReceivedConfirmed",
        "PaymentAttestationRetracted",
        "SettlementPaymentSentRecorded",
        "SettlementPaymentReceivedConfirmed",
        "SettlementPaymentAttestationRetracted",
        "DraftUpdated",
        "ClaimResolutionRequired",
        "CommissionReopened",
        "DeliveryHandoffRecorded"
    ]
};

export class CommissionClientError extends Error {
    constructor(message, code = "unknown", status = 0, details = null) {
        super(message);
        this.name = "CommissionClientError";
        this.code = code;
        this.status = status;
        // The refusal body as sent, for coded errors that carry data (claim_price_changed).
        this.details = details;
    }
}

export class CommissionBriefApiClient {
    constructor(publicId, fetchImpl = window.fetch.bind(window)) {
        if (!PUBLIC_ID_PATTERN.test(publicId)) {
            throw new CommissionClientError("This commission link has an invalid public identifier.", "invalid-public-id");
        }

        this.publicId = publicId;
        this.fetch = fetchImpl;
        this.briefPath = `/api/xivdata/commission-briefs/${encodeURIComponent(publicId)}`;
    }

    async load(participantSecret = null) {
        const headers = { "Accept": "application/json" };
        if (participantSecret) {
            headers["X-Commission-Participant"] = participantSecret;
        }

        const response = await this.fetch(this.briefPath, {
            method: "GET",
            headers,
            cache: "no-store",
            redirect: "error"
        });
        const projection = adaptBriefProjection(await adaptResponse(response));
        projection.projectionTag = optionalProjectionTag(
            response.headers.get("X-Commission-Projection-Tag"));
        return projection;
    }

    async command(command, payload, authorization) {
        const body = {
            protocolVersion: PROTOCOL_VERSION,
            publicBriefId: this.publicId,
            expectedProjectionRevision: authorization.expectedProjectionRevision,
            commandId: authorization.commandId,
            participantCapability: authorization.participantSecret ?? null,
            claimCapability: authorization.claimCapability ?? null,
            recoveryCapability: authorization.recoveryCapability ?? null,
            command: payload
        };

        const headers = {
            "Accept": "application/json",
            "Content-Type": "application/json"
        };
        if (authorization.accountAccessKey) {
            headers["X-Profile-Key"] = authorization.accountAccessKey;
        }
        const response = await this.fetch(
            `${this.briefPath}/commands/${encodeURIComponent(command)}`,
            {
                method: "POST",
                headers,
                redirect: "error",
                body: JSON.stringify(body)
            });
        return adaptResponse(response);
    }

    async loadDiscordIdentity(accessKey) {
        const key = optionalCapability(accessKey, "Account access key");
        if (!key) {
            throw new CommissionClientError(
                "The signed-in account credential is invalid.",
                "invalid-account-access");
        }
        return adaptResponse(await this.fetch(
            "/api/identity/v1/discord/",
            {
                headers: {
                    "Accept": "application/json",
                    "X-Profile-Key": key
                },
                cache: "no-store",
                redirect: "error"
            }));
    }

    async loadDiscordSignInStatus() {
        return adaptResponse(await this.fetch(
            "/api/identity/v1/signin/discord/status",
            {
                headers: { "Accept": "application/json" },
                cache: "no-store",
                redirect: "error"
            }));
    }

    // Whether the signed-in account may claim this commission without a claim link
    // (company members, and freelancers the company shares open commissions with).
    async loadAccountClaimStanding(accessKey) {
        const key = requiredCapability(accessKey, "Account access key");
        const result = requiredObject(await adaptResponse(await this.fetch(
            `${this.briefPath}/account-claim`,
            {
                headers: {
                    "Accept": "application/json",
                    "X-Profile-Key": key
                },
                cache: "no-store",
                redirect: "error"
            })), "Account claim standing");
        return { eligible: requiredBoolean(result.eligible, "Account claim eligibility") };
    }

    // The signed-in account's own characters the company already approved, so a
    // returning crafter claims as one of them without searching Lodestone again.
    async loadApprovedCharacters(accessKey) {
        const key = requiredCapability(accessKey, "Account access key");
        const result = requiredObject(await adaptResponse(await this.fetch(
            `${this.briefPath}/approved-characters`,
            {
                headers: {
                    "Accept": "application/json",
                    "X-Profile-Key": key
                },
                cache: "no-store",
                redirect: "error"
            })), "Approved characters");
        if (!Array.isArray(result.characters)) {
            throw new Error("Approved characters are missing.");
        }
        return result.characters.map(character => {
            const value = requiredObject(character, "Approved character");
            return {
                displayName: requiredText(value.characterName, "Approved character name"),
                worldName: requiredText(value.homeWorld, "Approved character home world"),
                dataCenter: optionalText(value.dataCenter),
                lodestoneCharacterId: requiredText(value.lodestoneCharacterId, "Approved character Lodestone ID"),
                lodestoneProfileUrl: requiredText(value.lodestoneProfileUrl, "Approved character Lodestone profile")
            };
        });
    }

    async loadMembershipStanding(accessKey) {
        const key = requiredCapability(accessKey, "Account access key");
        const result = requiredObject(await adaptResponse(await this.fetch(
            `${this.briefPath}/membership`,
            {
                headers: {
                    "Accept": "application/json",
                    "X-Profile-Key": key
                },
                cache: "no-store",
                redirect: "error"
            })), "Company membership standing");
        return {
            companyId: requiredGuid(result.companyId, "Company ID"),
            standing: requiredEnum(result.standing, MEMBERSHIP_STANDINGS, "Membership standing"),
            role: optionalText(result.role),
            canRequestMembership: requiredBoolean(result.canRequestMembership, "Membership request availability"),
            requestBlockedReason: optionalText(result.requestBlockedReason),
            accountProfileId: result.accountProfileId == null
                ? null
                : requiredGuid(result.accountProfileId, "Account profile ID")
        };
    }

    // Sent only after a claim has committed; the company's membership rules decide the outcome.
    async requestMembership(companyId, accessKey, requestNote = null) {
        const id = requiredGuid(companyId, "Company ID");
        const key = requiredCapability(accessKey, "Account access key");
        const note = optionalText(requestNote);
        const result = requiredObject(await adaptResponse(await this.fetch(
            `/api/trade/v1/companies/${encodeURIComponent(id)}/membership-requests`,
            {
                method: "POST",
                headers: {
                    "Accept": "application/json",
                    "Content-Type": "application/json",
                    "X-Profile-Key": key
                },
                cache: "no-store",
                redirect: "error",
                body: JSON.stringify({ requestNote: note })
            })), "Membership request");
        return {
            state: requiredText(result.state, "Membership state"),
            hasMembership: Boolean(result.hasMembership)
        };
    }

    async startDiscordSignIn(returnPath) {
        const path = requiredText(returnPath, "Discord return path");
        const response = await this.fetch(
            `/api/identity/v1/signin/discord/start?returnPath=${encodeURIComponent(path)}`,
            {
                method: "POST",
                headers: { "Accept": "application/json" },
                cache: "no-store",
                redirect: "error"
            });
        const result = await adaptResponse(response);
        return requiredHttpsUrl(result.authorizationUrl, "Discord authorization URL");
    }

    async exchangeDiscordBootstrap(bootstrapToken, participantCredential) {
        const bootstrap = optionalCapability(bootstrapToken, "Discord bootstrap");
        const participant = optionalCapability(
            participantCredential,
            "Participant credential");
        if (!bootstrap || !participant) {
            throw new CommissionClientError(
                "The Discord participant exchange is invalid.",
                "invalid-bootstrap");
        }

        const response = await this.fetch(
            "/api/identity/v1/discord/participant-exchanges",
            {
                method: "POST",
                headers: {
                    "Accept": "application/json",
                    "Content-Type": "application/json"
                },
                cache: "no-store",
                redirect: "error",
                body: JSON.stringify({
                    bootstrapToken: bootstrap,
                    participantCredential: participant
                })
            });
        const result = await adaptResponse(response);
        if (requiredText(result.publicBriefId, "Public brief ID") !== this.publicId) {
            throw new CommissionClientError(
                "The participant exchange returned a different commission.",
                "bootstrap-authority-mismatch");
        }
    }

    // Installs a fresh participant credential for the signed-in account that holds
    // the claim. The server decides ownership; any other account is refused.
    async installParticipantAccess(participantCredential, accessKey) {
        const participant = optionalCapability(
            participantCredential,
            "Participant credential");
        const key = optionalCapability(accessKey, "Account access key");
        if (!participant || !key) {
            throw new CommissionClientError(
                "The participant access request is invalid.",
                "invalid-authority");
        }

        const response = await this.fetch(`${this.briefPath}/participant-access`, {
            method: "POST",
            headers: {
                "Accept": "application/json",
                "Content-Type": "application/json",
                "X-Profile-Key": key
            },
            cache: "no-store",
            redirect: "error",
            body: JSON.stringify({ participantCredential: participant })
        });
        const projection = adaptBriefProjection(await adaptResponse(response));
        projection.projectionTag = optionalProjectionTag(
            response.headers.get("X-Commission-Projection-Tag"));
        return projection;
    }

    watch(participantSecret, projectionTag, onProjectionChanged, onState = () => {}) {
        if (typeof onProjectionChanged !== "function") {
            throw new CommissionClientError(
                "A commission projection callback is required.",
                "invalid-stream-callback");
        }

        let cursor = optionalProjectionTag(projectionTag);
        let stopped = false;
        let activeController = null;
        let reconnectCount = 0;
        const reportState = (connected, message, count) => {
            try {
                onState(connected, message, count);
            } catch {
                // Stream observation must not be broken by optional status UI.
            }
        };

        const run = async () => {
            if (!cursor) {
                reportState(false, "The commission service did not provide a projection tag.", reconnectCount);
                return;
            }

            while (!stopped) {
                activeController = new AbortController();
                try {
                    const headers = { "Accept": "text/event-stream" };
                    if (participantSecret) {
                        headers["X-Commission-Participant"] = participantSecret;
                    }
                    const streamPath = `${this.briefPath}/stream?projectionTag=${encodeURIComponent(cursor)}`;
                    const response = await this.fetch(streamPath, {
                        method: "GET",
                        headers,
                        cache: "no-store",
                        redirect: "error",
                        signal: activeController.signal
                    });
                    if (response.status === 401 || response.status === 404) {
                        reportState(false, "Commission stream authority is no longer available.", reconnectCount);
                        return;
                    }
                    if (!response.ok || !response.body) {
                        throw new CommissionClientError(
                            `The commission stream returned HTTP ${response.status}.`,
                            "commission-stream-unavailable",
                            response.status);
                    }

                    reportState(true, null, reconnectCount);
                    await readProjectionStream(response.body, async nextTag => {
                        if (stopped || nextTag === cursor) {
                            return;
                        }
                        const appliedTag = optionalProjectionTag(
                            await onProjectionChanged(nextTag));
                        if (appliedTag) {
                            cursor = appliedTag;
                        }
                    }, activeController.signal);
                    reconnectCount = 0;
                } catch (caught) {
                    if (stopped || caught?.name === "AbortError") {
                        return;
                    }
                    reconnectCount++;
                    reportState(false, caught?.message ?? "Commission stream interrupted.", reconnectCount);
                } finally {
                    activeController = null;
                }

                if (!stopped) {
                    activeController = new AbortController();
                    await waitForReconnect(
                        Math.min(15000, 500 * (2 ** Math.min(reconnectCount, 5))),
                        activeController.signal);
                    activeController = null;
                }
            }
        };

        void run().catch(caught => {
            if (!stopped) {
                reportState(
                    false,
                    caught?.message ?? "Commission stream stopped unexpectedly.",
                    reconnectCount);
            }
        });
        return {
            stop() {
                stopped = true;
                activeController?.abort();
            }
        };
    }
}

export class LodestoneExistenceClient {
    constructor(fetchImpl = window.fetch.bind(window)) {
        this.fetch = fetchImpl;
    }

    async search(characterName, worldName) {
        const query = new URLSearchParams({
            name: requiredText(characterName, "Character name"),
            world: requiredText(worldName, "Home world")
        });
        const result = await adaptResponse(await this.fetch(
            `/api/lodestone/crafters/search?${query}`,
            {
                headers: { "Accept": "application/json" },
                cache: "no-store"
            }));
        if (!result.succeeded || !Array.isArray(result.value)) {
            throw new CommissionClientError(
                result.errorMessage || "Lodestone could not verify that character.",
                "lodestone-search-failed");
        }

        return result.value.map(candidate => ({
            lodestoneCharacterId: requiredText(candidate.lodestoneCharacterId, "Lodestone character ID"),
            displayName: requiredText(candidate.displayName, "Character name"),
            worldName: requiredText(candidate.worldName, "Home world"),
            dataCenter: optionalText(candidate.dataCenter),
            lodestoneProfileUrl: requiredHttpsUrl(candidate.lodestoneProfileUrl, "Lodestone profile URL")
        }));
    }

    async preview(characterId) {
        const id = requiredText(characterId, "Lodestone character ID");
        const result = await adaptResponse(await this.fetch(
            `/api/lodestone/crafters/${encodeURIComponent(id)}/preview`,
            {
                headers: { "Accept": "application/json" },
                cache: "no-store"
            }));
        if (!result.succeeded || !result.value) {
            throw new CommissionClientError(
                result.errorMessage || "Lodestone could not load that character.",
                "lodestone-preview-failed");
        }

        return {
            lodestoneCharacterId: requiredText(result.value.lodestoneCharacterId, "Lodestone character ID"),
            displayName: requiredText(result.value.displayName, "Character name"),
            worldName: requiredText(result.value.worldName, "Home world"),
            dataCenter: optionalText(result.value.dataCenter),
            lodestoneProfileUrl: requiredHttpsUrl(result.value.lodestoneProfileUrl, "Lodestone profile URL"),
            avatarUrl: optionalHttpsUrl(result.value.avatarUrl),
            freeCompanyName: optionalText(result.value.freeCompanyName),
            retrievedAtUtc: requiredDate(result.value.retrievedAtUtc, "Lodestone retrieval time")
        };
    }
}

// A claim saved before the claimant-character rename still names its character
// "provisionalCrafter" and carries retired contact fields. Replay it in the current
// shape so an in-flight claim survives the release instead of being refused.
function upgradeLegacyPendingClaim(access) {
    const payload = access.pending?.kind === "claim" ? access.pending.payload : null;
    if (!payload?.provisionalCrafter || payload.claimantCharacter) {
        return access;
    }
    const { provisionalCrafter, ...rest } = payload;
    const { provisionalCrafterId, contactMethod, contactValue, ...character } = provisionalCrafter;
    return {
        ...access,
        pending: {
            ...access.pending,
            payload: {
                ...rest,
                claimIdentityVersion: 2,
                claimantCharacter: { claimantCharacterId: provisionalCrafterId, ...character }
            }
        }
    };
}

export class ParticipantAccessStore {
    constructor(publicId, storage = window.localStorage) {
        this.publicId = publicId;
        this.storage = storage;
        this.key = `${ACCESS_STORAGE_PREFIX}${publicId}`;
    }

    load() {
        let serialized;
        try {
            serialized = this.storage.getItem(this.key);
        } catch {
            throw new CommissionClientError(
                "Browser storage is unavailable. Claim and recovery are blocked because a new participant secret cannot be saved before the command.",
                "storage-unavailable");
        }

        if (!serialized) {
            return null;
        }

        try {
            const value = JSON.parse(serialized);
            if (value.version !== 1 ||
                value.publicId !== this.publicId ||
                typeof value.participantSecret !== "string" ||
                value.participantSecret.length < 40) {
                throw new Error("Invalid participant access record.");
            }
            return upgradeLegacyPendingClaim(value);
        } catch {
            throw new CommissionClientError(
                "Saved participant access is damaged. Open your private workspace link or signed-in company workspace.",
                "invalid-saved-access");
        }
    }

    beginAuthorityExchange(kind, payload) {
        const existing = this.load();
        if (existing?.pending?.kind === kind) {
            return existing;
        }

        const access = {
            version: 1,
            publicId: this.publicId,
            participantSecret: createSecret(),
            savedAtUtc: new Date().toISOString(),
            pending: {
                kind,
                commandId: crypto.randomUUID(),
                payload,
                createdAtUtc: new Date().toISOString()
            }
        };
        this.save(access);
        return access;
    }

    completeAuthorityExchange(access) {
        this.save({
            ...access,
            savedAtUtc: new Date().toISOString(),
            pending: null
        });
    }

    adoptParticipantSecret(participantSecret) {
        const secret = optionalCapability(
            participantSecret,
            "Participant capability");
        if (!secret) {
            throw new CommissionClientError(
                "The private participant link is incomplete.",
                "invalid-authority");
        }

        const access = {
            version: 1,
            publicId: this.publicId,
            participantSecret: secret,
            savedAtUtc: new Date().toISOString(),
            pending: null
        };
        this.save(access);
        return access;
    }

    save(access) {
        try {
            this.storage.setItem(this.key, JSON.stringify(access));
        } catch {
            throw new CommissionClientError(
                "Browser storage could not save participant access. No command was sent.",
                "storage-write-failed");
        }
    }

    discard() {
        try {
            this.storage.removeItem(this.key);
        } catch {
            throw new CommissionClientError(
                "Damaged participant access could not be cleared from browser storage.",
                "storage-write-failed");
        }
    }
}

export class PortableClaimAccountStore {
    constructor(publicId, storage = window.localStorage) {
        this.publicId = publicId;
        this.storage = storage;
        this.accountKey = `${ACCOUNT_STORAGE_PREFIX}${publicId}`;
        this.signInKey = `${SIGN_IN_STORAGE_PREFIX}${publicId}`;
    }

    loadAccount() {
        return this.#load(this.accountKey, "signed-in account", value => ({
            version: 1,
            publicId: this.publicId,
            accessKey: requiredCapability(value.accessKey, "Account access key"),
            savedAtUtc: requiredDate(value.savedAtUtc, "Account sign-in time")
        }));
    }

    beginSignIn(claimCapability = null) {
        const pending = {
            version: 1,
            publicId: this.publicId,
            claimCapability: optionalCapability(claimCapability, "Claim capability"),
            savedAtUtc: new Date().toISOString()
        };
        this.#save(this.signInKey, pending, "Discord sign-in return");
        return pending;
    }

    completeSignIn(location = window.location) {
        const fragment = new URLSearchParams(location.hash.replace(/^#/, ""));
        const accessKey = fragment.get("signin");
        const error = fragment.get("signin-error");
        if (!accessKey && !error) return null;

        const pending = this.#load(this.signInKey, "Discord sign-in return", value => ({
            version: 1,
            publicId: this.publicId,
            claimCapability: optionalCapability(value.claimCapability, "Claim capability"),
            savedAtUtc: requiredDate(value.savedAtUtc, "Discord sign-in start time")
        }));
        if (error) {
            return {
                kind: "error",
                error: optionalText(error) ?? "invalid-state",
                claimCapability: pending?.claimCapability ?? null
            };
        }
        if (!pending) {
            throw new CommissionClientError(
                "Discord sign-in returned without its saved commission context.",
                "missing-signin-return");
        }

        const account = {
            version: 1,
            publicId: this.publicId,
            accessKey: requiredCapability(accessKey, "Account access key"),
            savedAtUtc: new Date().toISOString()
        };
        this.#save(this.accountKey, account, "signed-in account");
        this.#remove(this.signInKey, "Discord sign-in return");
        return {
            kind: "signin",
            account,
            claimCapability: pending.claimCapability
        };
    }

    discardAccount() {
        this.#remove(this.accountKey, "signed-in account");
    }

    #load(key, label, adapt) {
        let serialized;
        try {
            serialized = this.storage.getItem(key);
        } catch {
            throw new CommissionClientError(
                `Browser storage cannot read the ${label}.`,
                "storage-unavailable");
        }
        if (!serialized) return null;
        try {
            const value = JSON.parse(serialized);
            if (value.version !== 1 || value.publicId !== this.publicId) {
                throw new Error("Stored authority belongs to another commission.");
            }
            return adapt(value);
        } catch {
            throw new CommissionClientError(
                `The saved ${label} is damaged.`,
                "invalid-saved-access");
        }
    }

    #save(key, value, label) {
        try {
            this.storage.setItem(key, JSON.stringify(value));
        } catch {
            throw new CommissionClientError(
                `Browser storage could not save the ${label}.`,
                "storage-write-failed");
        }
    }

    #remove(key, label) {
        try {
            this.storage.removeItem(key);
        } catch {
            throw new CommissionClientError(
                `Browser storage could not clear the ${label}.`,
                "storage-write-failed");
        }
    }
}

// Durable "also request membership" intent, saved before the claim is sent so a
// committed claim can always finish or retry its membership request. It is bound
// to the requesting account and to the claim's claimant character identity.
export class PortableMembershipRequestStore {
    constructor(publicId, storage = window.localStorage) {
        this.publicId = publicId;
        this.storage = storage;
        this.key = `${MEMBERSHIP_INTENT_STORAGE_PREFIX}${publicId}`;
    }

    load() {
        let serialized;
        try {
            serialized = this.storage.getItem(this.key);
        } catch {
            return null;
        }
        if (!serialized) return null;
        try {
            const value = JSON.parse(serialized);
            if (value.version !== 2 || value.publicId !== this.publicId) {
                throw new Error("version mismatch");
            }
            return {
                version: 2,
                publicId: this.publicId,
                companyId: requiredGuid(value.companyId, "Company ID"),
                accountProfileId: requiredGuid(value.accountProfileId, "Account profile ID"),
                // Intents saved before the rename carry the same ID as provisionalCrafterId.
                claimantCharacterId: requiredGuid(
                    value.claimantCharacterId ?? value.provisionalCrafterId,
                    "Claimant character ID"),
                requestNote: optionalText(value.requestNote),
                state: requiredEnum(value.state, ["intended", "sent", "failed"], "Membership request state"),
                error: value.error
                    ? {
                        code: optionalText(value.error.code) ?? "unknown",
                        message: optionalText(value.error.message) ?? "The membership request failed."
                    }
                    : null,
                savedAtUtc: requiredDate(value.savedAtUtc, "Membership request time")
            };
        } catch {
            this.discard();
            return null;
        }
    }

    save(binding, requestNote, state = "intended", error = null) {
        const intent = {
            version: 2,
            publicId: this.publicId,
            companyId: requiredGuid(binding.companyId, "Company ID"),
            accountProfileId: requiredGuid(binding.accountProfileId, "Account profile ID"),
            claimantCharacterId: requiredGuid(binding.claimantCharacterId, "Claimant character ID"),
            requestNote: optionalText(requestNote),
            state,
            error,
            savedAtUtc: new Date().toISOString()
        };
        try {
            this.storage.setItem(this.key, JSON.stringify(intent));
        } catch {
            throw new CommissionClientError(
                "Browser storage could not save the membership request. No claim was sent.",
                "storage-write-failed");
        }
        return intent;
    }

    discard() {
        try {
            this.storage.removeItem(this.key);
        } catch {
            // Nothing durable to clean up.
        }
    }
}

// Best-effort read of the account key the main Craft Architect app remembers on this
// origin. It never creates or upgrades the app's database, and any failure means
// "no saved account" rather than an error.
export async function readRememberedProfileAccessKey(factory = globalThis.indexedDB) {
    let database = null;
    try {
        if (!factory || typeof factory.databases !== "function") return null;
        const databases = await factory.databases();
        if (!databases.some(item => item?.name === PERSONAL_DATABASE_NAME)) return null;
        database = await new Promise((resolve, reject) => {
            const request = factory.open(PERSONAL_DATABASE_NAME);
            request.onupgradeneeded = () => request.transaction?.abort();
            request.onsuccess = () => resolve(request.result);
            request.onerror = () => reject(request.error);
            request.onblocked = () => reject(new Error("The app database is busy."));
        });
        if (!database.objectStoreNames.contains(PERSONAL_SETTINGS_STORE)) return null;
        const record = await new Promise((resolve, reject) => {
            const request = database
                .transaction([PERSONAL_SETTINGS_STORE], "readonly")
                .objectStore(PERSONAL_SETTINGS_STORE)
                .get(PROFILE_ACCESS_KEY_SETTING);
            request.onsuccess = () => resolve(request.result);
            request.onerror = () => reject(request.error);
        });
        const value = typeof record?.value === "string" ? JSON.parse(record.value) : null;
        return typeof value === "string" && CAPABILITY_PATTERN.test(value) ? value : null;
    } catch {
        return null;
    } finally {
        database?.close();
    }
}

export function readCapabilityFragment(location = window.location) {
    const fragment = new URLSearchParams(location.hash.replace(/^#/, ""));
    const claimCapability = optionalCapability(fragment.get("claim"), "Claim capability");
    const recoveryAuthority = optionalText(fragment.get("recover"));
    const bootstrapToken = optionalCapability(fragment.get("bootstrap"), "Discord bootstrap");
    const participantCapability = optionalCapability(
        fragment.get("participant"),
        "Participant capability");
    if ([
        claimCapability,
        recoveryAuthority,
        bootstrapToken,
        participantCapability
    ].filter(Boolean).length > 1) {
        throw new CommissionClientError(
            "This link contains conflicting authority. Ask for a fresh link.",
            "ambiguous-authority");
    }
    if (!recoveryAuthority) {
        return {
            claimCapability,
            recoveryCapability: null,
            recoveryGrantId: null,
            bootstrapToken,
            participantCapability
        };
    }

    const separator = recoveryAuthority.indexOf(".");
    if (separator <= 0 || separator === recoveryAuthority.length - 1) {
        throw new CommissionClientError(
            "This recovery link is malformed. Ask the commissioner for a fresh link.",
            "invalid-recovery-authority");
    }
    return {
        claimCapability: null,
        recoveryGrantId: requiredGuid(
            recoveryAuthority.slice(0, separator),
            "Recovery grant ID"),
        recoveryCapability: optionalCapability(
            recoveryAuthority.slice(separator + 1),
            "Recovery capability"),
        bootstrapToken: null,
        participantCapability: null
    };
}

export function replaceParticipantCapabilityFragment(
    participantSecret,
    history = window.history,
    location = window.location) {
    const secret = optionalCapability(
        participantSecret,
        "Participant capability");
    if (!secret) {
        throw new CommissionClientError(
            "Participant access cannot be placed in an incomplete private link.",
            "invalid-authority");
    }

    const fragment = new URLSearchParams({ participant: secret });
    history.replaceState(
        null,
        "",
        `${location.pathname}${location.search}#${fragment.toString()}`);
}

export function replaceClaimCapabilityFragment(
    claimCapability,
    history = window.history,
    location = window.location) {
    const capability = requiredCapability(claimCapability, "Claim capability");
    const fragment = new URLSearchParams({ claim: capability });
    history.replaceState(
        null,
        "",
        `${location.pathname}${location.search}#${fragment.toString()}`);
}

export async function loadPortableCommissionProjection(
    client,
    capabilities,
    access) {
    const participantCapability = capabilities?.participantCapability ?? null;
    const hasAuthorityFragment = Boolean(
        capabilities?.claimCapability ||
        capabilities?.recoveryCapability ||
        capabilities?.bootstrapToken ||
        participantCapability);
    const loadSecret = participantCapability ??
        (access?.pending || !hasAuthorityFragment
            ? access?.participantSecret ?? null
            : null);

    try {
        const projection = await client.load(loadSecret);
        const savedParticipantCanResumeSharedClaimLink = Boolean(
            capabilities?.claimCapability &&
            !access?.pending &&
            access?.participantSecret &&
            projection?.kind === "public" &&
            projection.public?.isClaimed);
        if (savedParticipantCanResumeSharedClaimLink) {
            try {
                return {
                    projection: await client.load(access.participantSecret),
                    participantCapability: null
                };
            } catch (caught) {
                if (!(caught instanceof CommissionClientError) ||
                    caught.status !== 401) {
                    throw caught;
                }
            }
        }

        return {
            projection,
            participantCapability
        };
    } catch (caught) {
        const savedParticipantCanRepairStaleLink =
            caught instanceof CommissionClientError &&
            caught.status === 401 &&
            Boolean(
                participantCapability &&
                access?.participantSecret &&
                access.participantSecret !== participantCapability);
        if (savedParticipantCanRepairStaleLink) {
            return {
                projection: await client.load(access.participantSecret),
                participantCapability: null
            };
        }

        const pendingAuthorityIsNotInstalled =
            caught instanceof CommissionClientError &&
            caught.status === 401 &&
            Boolean(loadSecret && access?.pending);
        // A saved participant credential the host rejects belongs to a claim that ended
        // (released, replaced, or revoked); this browser falls back to the public view.
        const savedParticipantWasRevoked =
            caught instanceof CommissionClientError &&
            caught.status === 401 &&
            !hasAuthorityFragment &&
            !access?.pending &&
            Boolean(loadSecret && loadSecret === access?.participantSecret);
        if (!pendingAuthorityIsNotInstalled && !savedParticipantWasRevoked) throw caught;
        return {
            projection: await client.load(),
            participantCapability,
            discardSavedAccess: savedParticipantWasRevoked
        };
    }
}

export function createCommandAuthorization(projection, access, capability = {}, commandId = crypto.randomUUID()) {
    return {
        expectedProjectionRevision: projection.public.projectionRevision,
        commandId,
        participantSecret: access?.participantSecret ?? null,
        claimCapability: capability.claimCapability ?? null,
        recoveryCapability: capability.recoveryCapability ?? null,
        accountAccessKey: capability.accountAccessKey ?? null
    };
}

export function resolveParticipantPreworkChoices(projection) {
    if (projection?.kind !== "participant") {
        return {
            paymentPending: false,
            materialsPending: false,
            materialsReady: false,
            choices: []
        };
    }

    const paymentPending = projection.public.gates.payment === "Pending";
    const materialsPending = projection.public.gates.companyMaterials === "Pending";
    const hasPaymentReceiptEvidence = Boolean(projection.payment?.crafterReceived);
    const materialsReady = materialsPending &&
        projection.companyMaterialsReadyForHandoff;
    const choices = [];

    if (paymentPending && !hasPaymentReceiptEvidence) {
        choices.push("confirm-advance-payment");
    }
    if (materialsReady) {
        choices.push("acknowledge-company-materials");
    }
    if (paymentPending) {
        choices.push("request-payment-schedule-change");
        if (hasPaymentReceiptEvidence) {
            choices.push("retract-advance-payment-confirmation");
        }
    }

    return { paymentPending, materialsPending, materialsReady, choices };
}

export function adaptBriefProjection(payload) {
    const isParticipant = Boolean(payload?.public);
    const publicBrief = adaptPublicBrief(isParticipant ? payload.public : payload);
    if (!isParticipant) {
        return {
            kind: "public",
            public: publicBrief,
            claimantCharacter: null,
            participantCapabilityRevision: null,
            payment: null,
            companyMaterialsReadyForHandoff: false,
            settlementPayment: null,
            activity: []
        };
    }

    return {
        kind: "participant",
        participantAcknowledgedTermsVersion: payload.participantAcknowledgedTermsVersion ?? null,
        termsComparisons: payload.termsComparisons == null ? null : requiredArray(payload.termsComparisons, "Terms comparisons").map(adaptTermsComparison),
        permittedTermsVersions: payload.permittedTermsVersions == null ? null : requiredArray(payload.permittedTermsVersions, "Permitted terms").map(adaptHistoricalTerms),
        public: publicBrief,
        claimantCharacter: payload.claimantCharacter
            ? adaptClaimantCharacter(payload.claimantCharacter)
            : null,
        claimAccountEvidence: payload.claimAccountEvidence
            ? adaptClaimAccountEvidence(payload.claimAccountEvidence)
            : null,
        participantCapabilityRevision: requiredInteger(
            payload.participantCapabilityRevision,
            "Participant capability revision",
            0),
        payment: adaptParticipantPayment(
            requiredObject(payload.payment, "Participant payment state")),
        companyMaterialsReadyForHandoff: requiredBoolean(
            payload.companyMaterialsReadyForHandoff,
            "Company material handoff readiness"),
        settlementPayment: adaptSettlementPayment(
            requiredObject(payload.settlementPayment, "Participant settlement state")),
        activity: requiredArray(payload.activity, "Participant activity").map(adaptParticipantActivity)
    };
}

function adaptHistoricalTerms(value) {
    try {
        return adaptPublicTerms(requiredObject(value, "Saved terms"));
    } catch (error) {
        if (!(error instanceof CommissionClientError)) throw error;
        return {
            version: Number.isInteger(value?.version) && value.version >= 1 ? value.version : null,
            unavailableReason: "This saved version could not be validated. Current published terms remain available."
        };
    }
}

function adaptTermsComparison(value) {
    const diff = requiredObject(value, "Terms comparison");
    return {
        beforeVersion: requiredInteger(diff.beforeVersion, "Before version", 1),
        afterVersion: requiredInteger(diff.afterVersion, "After version", 1),
        available: requiredBoolean(diff.available, "Comparison availability"),
        unavailableReason: diff.unavailableReason == null ? null : requiredText(diff.unavailableReason, "Comparison gap"),
        evidenceChanged: requiredBoolean(diff.evidenceChanged, "Evidence change"),
        changes: requiredArray(diff.changes, "Term changes").map(row => ({
            term: requiredText(row.term, "Changed term"), before: String(row.before ?? ""), after: String(row.after ?? "")
        })),
        payment: requiredArray(diff.payment, "Payment changes").map(row => ({
            component: requiredText(row.component, "Payment component"),
            before: requiredNumber(row.before, "Recorded before amount"),
            after: requiredNumber(row.after, "Recorded after amount")
        }))
    };
}

function adaptSettlementPayment(value) {
    const settlement = {
        termsVersion: requiredInteger(value.termsVersion ?? 0, "Settlement terms version", 0),
        commissionerSent: value.commissionerSent
            ? adaptPaymentAttestation(value.commissionerSent, "Commissioner settlement payment")
            : null,
        crafterReceived: value.crafterReceived
            ? adaptPaymentAttestation(value.crafterReceived, "Crafter settlement payment")
            : null
    };
    return {
        ...settlement,
        confirmationCount:
            Number(Boolean(settlement.commissionerSent)) +
            Number(Boolean(settlement.crafterReceived))
    };
}

function adaptParticipantPayment(value) {
    return {
        state: requiredEnum(value.state, enumMaps.clearance, "Payment clearance"),
        termsVersion: requiredInteger(value.termsVersion ?? 0, "Payment terms version", 0),
        commissionerSent: value.commissionerSent
            ? adaptPaymentAttestation(value.commissionerSent, "Commissioner payment")
            : null,
        crafterReceived: value.crafterReceived
            ? adaptPaymentAttestation(value.crafterReceived, "Crafter payment")
            : null
    };
}

function adaptPaymentAttestation(value, label) {
    return {
        termsVersion: requiredInteger(value.termsVersion, `${label} terms version`, 1),
        recordedAtUtc: requiredDate(value.recordedAtUtc, `${label} time`),
        note: requiredText(value.note, `${label} note`)
    };
}

async function adaptResponse(response) {
    let payload = null;
    try {
        payload = await response.json();
    } catch {
        if (response.ok) {
            throw new CommissionClientError(
                "The commission service returned an empty or invalid response.",
                "invalid-response",
                response.status);
        }
    }

    if (response.ok) {
        return payload;
    }

    const code = optionalText(payload?.errorCode) ??
        optionalText(payload?.error) ??
        optionalText(payload?.code) ??
        optionalText(payload?.error?.code) ??
        statusCode(response.status);
    const message = optionalText(payload?.errorMessage) ??
        optionalText(payload?.message) ??
        optionalText(payload?.error?.message) ??
        statusMessage(response.status);
    throw new CommissionClientError(
        message,
        code,
        response.status,
        payload && typeof payload === "object" ? payload : null);
}

function adaptPublicBrief(source) {
    const brief = requiredObject(source, "Public commission brief");
    const terms = adaptPublicTerms(requiredObject(brief.terms, "Public commission terms"));
    const progress = requiredArray(brief.outputProgress, "Public output progress").map(adaptPublicProgress);
    const termLines = new Map(terms.outputs.map(output => [output.lineId, output]));
    const progressLines = new Set(progress.map(item => item.lineId));
    if (termLines.size !== terms.outputs.length ||
        progressLines.size !== progress.length ||
        progress.some(item => {
            const term = termLines.get(item.lineId);
            return !term ||
                term.itemId !== item.itemId ||
                term.requiredQuantity !== item.requiredQuantity;
        })) {
        throw new CommissionClientError(
            "Output progress does not match the accepted commission terms.",
            "invalid-output-progress");
    }

    return {
        claimIdentityVersion: brief.claimIdentityVersion ?? null,
        publicBriefId: requiredText(brief.publicBriefId, "Public brief ID"),
        commissionId: requiredGuid(brief.commissionId, "Commission ID"),
        title: requiredText(brief.title, "Commission title"),
        companyDisplayName: requiredText(brief.companyDisplayName, "Company display name"),
        reference: requiredText(brief.reference, "Commission reference"),
        viewState: requiredEnum(brief.viewState, enumMaps.viewState, "Public view state"),
        isTestFixture: requiredBoolean(brief.isTestFixture, "Test fixture state"),
        terms,
        status: requiredEnum(brief.status, enumMaps.status, "Commission status"),
        gates: adaptPublicGates(requiredObject(brief.gates, "Public pre-work gates")),
        clearedToWork: requiredBoolean(brief.clearedToWork, "Work clearance"),
        isClaimed: requiredBoolean(brief.isClaimed, "Claim state"),
        requiresManualResolution: requiredBoolean(
            brief.requiresManualResolution,
            "Manual resolution state"),
        outputProgress: progress,
        deliveryReadiness: adaptPublicReadiness(
            requiredObject(brief.deliveryReadiness, "Public delivery readiness")),
        settlementState: requiredEnum(brief.settlementState, enumMaps.settlement, "Settlement state"),
        closed: requiredBoolean(brief.closed, "Closed state"),
        projectionRevision: requiredInteger(brief.projectionRevision, "Projection revision", 0)
    };
}

function adaptPublicTerms(terms) {
    const outputs = requiredArray(terms.outputs, "Requested outputs").map(adaptOutputTerm);
    const materials = requiredArray(terms.materials, "Material terms").map(adaptMaterialTerm);
    if (new Set(outputs.map(item => item.lineId)).size !== outputs.length ||
        new Set(materials.map(item => item.lineId)).size !== materials.length) {
        throw new CommissionClientError(
            "The accepted terms contain duplicate line identities.",
            "invalid-projection");
    }
    return {
        version: requiredInteger(terms.version, "Terms version", 1),
        outputs,
        materials,
        payment: adaptPayment(requiredObject(terms.payment, "Payment terms")),
        deliveryInstructions: optionalText(terms.deliveryInstructions),
        pricingEvidence: adaptEvidence(requiredObject(terms.pricingEvidence, "Pricing evidence")),
        contactInstructions: optionalText(terms.contactInstructions)
    };
}

function adaptOutputTerm(value) {
    return {
        lineId: requiredGuid(value.lineId, "Output line ID"),
        itemId: requiredInteger(value.itemId, "Output item ID", 1),
        name: requiredText(value.name, "Output name"),
        requiredQuantity: requiredInteger(value.requiredQuantity, "Output quantity", 1),
        mustBeHq: requiredBoolean(value.mustBeHq, "Output quality")
    };
}

function adaptMaterialTerm(value) {
    return {
        lineId: requiredGuid(value.lineId, "Material line ID"),
        itemId: requiredInteger(value.itemId, "Material item ID", 1),
        name: requiredText(value.name, "Material name"),
        quantity: requiredInteger(value.quantity, "Material quantity", 1),
        requiresHq: requiredBoolean(value.requiresHq, "Material quality"),
        responsibility: requiredEnum(
            value.responsibility,
            enumMaps.materialResponsibility,
            "Material responsibility"),
        unitCost: requiredNumber(value.unitCost, "Material unit cost", 0),
        totalCost: requiredNumber(value.totalCost, "Material total cost", 0)
    };
}

function adaptPayment(value) {
    return {
        schedule: requiredEnum(value.schedule, enumMaps.paymentSchedule, "Payment schedule"),
        contractLabel: /^labor \+ material-value bonus$/i.test(value.contractLabel) ? "Agreed payment terms" : requiredText(value.contractLabel, "Payment contract"),
        materialReimbursement: requiredNumber(
            value.materialReimbursement,
            "Material reimbursement",
            0),
        historicalAmount: requiredNumber(value.materialAdjustment ?? 0, "Historical payment", 0),
        craftLabor: requiredNumber(value.craftLabor, "Craft labor", 0),
        total: requiredNumber(value.total, "Total payment", 0),
        customTerms: optionalText(value.customTerms),
        craftSynthCount: requiredInteger(
            value.craftSynthCount ?? 0,
            "Craft synth count",
            0),
        gilPerSynth: requiredNumber(value.gilPerSynth ?? 0, "Gil per synth", 0)
    };
}

function adaptEvidence(value) {
    return {
        costBasis: requiredText(value.costBasis, "Pricing cost basis"),
        marketScope: requiredText(value.marketScope, "Pricing market scope"),
        location: requiredText(value.location, "Pricing location"),
        capturedAtUtc: requiredDate(value.capturedAtUtc, "Pricing capture time")
    };
}

function adaptPublicGates(value) {
    return {
        identity: requiredEnum(value.identity, enumMaps.clearance, "Identity clearance"),
        payment: requiredEnum(value.payment, enumMaps.clearance, "Payment clearance"),
        companyMaterials: requiredEnum(
            value.companyMaterials,
            enumMaps.clearance,
            "Company material clearance")
    };
}

function adaptPublicProgress(value) {
    const requiredQuantity = requiredInteger(value.requiredQuantity, "Required quantity", 1);
    const completedQuantity = requiredInteger(value.completedQuantity, "Completed quantity", 0);
    const readyQuantity = requiredInteger(value.readyQuantity, "Compatibility delivery quantity", 0);
    const acceptedQuantity = requiredInteger(value.acceptedQuantity, "Accepted quantity", 0);
    if (completedQuantity > requiredQuantity ||
        readyQuantity > completedQuantity ||
        acceptedQuantity > readyQuantity) {
        throw new CommissionClientError(
            "The commission service returned impossible output quantities.",
            "invalid-output-quantities");
    }
    return {
        lineId: requiredGuid(value.lineId, "Progress line ID"),
        itemId: requiredInteger(value.itemId, "Progress item ID", 1),
        requiredQuantity,
        completedQuantity,
        readyQuantity,
        acceptedQuantity,
        updatedAtUtc: requiredDate(value.updatedAtUtc, "Progress update time")
    };
}

function adaptPublicReadiness(value) {
    return {
        isReady: requiredBoolean(value.isReady, "Delivery readiness"),
        declaredAtUtc: optionalDate(value.declaredAtUtc, "Readiness declaration time"),
        withdrawnAtUtc: optionalDate(value.withdrawnAtUtc, "Readiness withdrawal time")
    };
}

function adaptClaimantCharacter(value) {
    return {
        claimantCharacterId: requiredGuid(value.claimantCharacterId, "Claimant character ID"),
        characterName: requiredText(value.characterName, "Character name"),
        homeWorld: requiredText(value.homeWorld, "Home world"),
        discordUserId: optionalText(value.discordUserId),
        discordDisplayNameSnapshot: optionalText(value.discordDisplayNameSnapshot),
        lodestoneCharacterId: requiredText(value.lodestoneCharacterId, "Lodestone character ID"),
        lodestoneProfileUrl: requiredHttpsUrl(value.lodestoneProfileUrl, "Lodestone profile URL"),
        submittedAtUtc: requiredDate(value.submittedAtUtc, "Identity submission time")
    };
}

function adaptParticipantActivity(value) {
    return {
        eventId: requiredGuid(value.eventId, "Activity event ID"),
        commissionRevision: requiredInteger(value.commissionRevision, "Activity revision", 1),
        actorKind: requiredEnum(value.actorKind, enumMaps.actorKind, "Activity actor kind"),
        actorDisplayName: optionalText(value.actorDisplayName),
        sourceSurface: requiredEnum(value.sourceSurface, enumMaps.sourceSurface, "Activity source"),
        createdAtUtc: requiredDate(value.createdAtUtc, "Activity time"),
        kind: Number.isSafeInteger(value.kind) && value.kind >= enumMaps.activityKind.length ||
            typeof value.kind === "string" && value.kind && !enumMaps.activityKind.includes(value.kind)
            ? "CommissionActivity"
            : requiredEnum(value.kind, enumMaps.activityKind, "Activity kind"),
        termsVersion: requiredInteger(value.termsVersion, "Activity terms version", 1),
        comment: optionalText(value.comment)
    };
}

async function readProjectionStream(body, onProjectionTag, signal) {
    const reader = body.getReader();
    const decoder = new TextDecoder();
    let buffer = "";
    try {
        while (!signal.aborted) {
            const read = await reader.read();
            if (read.done) return;
            buffer += decoder.decode(read.value, { stream: true });
            buffer = buffer.replace(/\r\n/g, "\n");
            let boundary;
            while ((boundary = buffer.indexOf("\n\n")) >= 0) {
                const frame = buffer.slice(0, boundary);
                buffer = buffer.slice(boundary + 2);
                const projectionTag = parseProjectionFrame(frame);
                if (projectionTag) {
                    await onProjectionTag(projectionTag);
                }
            }
        }
    } finally {
        reader.releaseLock();
    }
}

function parseProjectionFrame(frame) {
    if (!frame || frame.startsWith(":")) return null;
    let eventName = "message";
    let eventId = null;
    let data = "";
    for (const line of frame.split("\n")) {
        if (line.startsWith("event:")) {
            eventName = line.slice(6).trim();
        } else if (line.startsWith("id:")) {
            eventId = optionalProjectionTag(line.slice(3).trim());
        } else if (line.startsWith("data:")) {
            data += line.slice(5).trim();
        }
    }
    if (eventName !== "commission-projection" || !eventId || !data) return null;
    const payload = JSON.parse(data);
    const dataTag = optionalProjectionTag(payload?.projectionTag);
    return dataTag === eventId ? dataTag : null;
}

function optionalProjectionTag(value) {
    return typeof value === "string" && PROJECTION_TAG_PATTERN.test(value)
        ? value
        : null;
}

function waitForReconnect(milliseconds, signal) {
    return new Promise(resolve => {
        if (signal.aborted) {
            resolve();
            return;
        }

        const finish = () => {
            clearTimeout(timer);
            signal.removeEventListener("abort", finish);
            resolve();
        };
        const timer = setTimeout(finish, milliseconds);
        signal.addEventListener("abort", finish, { once: true });
    });
}

export function createParticipantSecret() {
    return createSecret();
}

function createSecret() {
    const bytes = crypto.getRandomValues(new Uint8Array(32));
    return btoa(String.fromCharCode(...bytes))
        .replaceAll("+", "-")
        .replaceAll("/", "_")
        .replaceAll("=", "");
}

function requiredObject(value, label) {
    if (!value || typeof value !== "object" || Array.isArray(value)) {
        throw new CommissionClientError(`${label} is missing from the projection.`, "invalid-projection");
    }
    return value;
}

function requiredArray(value, label) {
    if (!Array.isArray(value)) {
        throw new CommissionClientError(`${label} is missing from the projection.`, "invalid-projection");
    }
    return value;
}

function requiredText(value, label) {
    if (typeof value !== "string" || !value.trim()) {
        throw new CommissionClientError(`${label} is missing or invalid.`, "invalid-projection");
    }
    return value.trim();
}

function optionalText(value) {
    return typeof value === "string" && value.trim() ? value.trim() : null;
}

function optionalCapability(value, label) {
    const text = optionalText(value);
    if (text && !CAPABILITY_PATTERN.test(text)) {
        throw new CommissionClientError(`${label} is invalid.`, "invalid-authority");
    }
    return text;
}

function adaptClaimAccountEvidence(value) {
    const evidence = requiredObject(value, "Verified Discord claim account");
    const discordUserId = requiredText(
        evidence.discordUserId,
        "Verified Discord user ID");
    if (!DISCORD_USER_ID_PATTERN.test(discordUserId)) {
        throw new CommissionClientError(
            "Verified Discord user ID is invalid.",
            "invalid-projection");
    }
    return {
        profileId: requiredGuid(evidence.profileId, "Claim account profile ID"),
        discordUserId,
        discordDisplayNameSnapshot: requiredText(
            evidence.discordDisplayNameSnapshot,
            "Verified Discord display name")
    };
}

function requiredCapability(value, label) {
    const capability = optionalCapability(value, label);
    if (!capability) {
        throw new CommissionClientError(`${label} is missing.`, "invalid-authority");
    }
    return capability;
}

function requiredGuid(value, label) {
    const text = requiredText(value, label);
    if (!GUID_PATTERN.test(text)) {
        throw new CommissionClientError(`${label} is invalid.`, "invalid-projection");
    }
    return text;
}

function requiredInteger(value, label, minimum) {
    if (!Number.isSafeInteger(value) || value < minimum) {
        throw new CommissionClientError(`${label} is missing or invalid.`, "invalid-projection");
    }
    return value;
}

function requiredNumber(value, label, minimum) {
    if (typeof value !== "number" || !Number.isFinite(value) || value < minimum) {
        throw new CommissionClientError(`${label} is missing or invalid.`, "invalid-projection");
    }
    return value;
}

function requiredBoolean(value, label) {
    if (typeof value !== "boolean") {
        throw new CommissionClientError(`${label} is missing or invalid.`, "invalid-projection");
    }
    return value;
}

function requiredDate(value, label) {
    const date = new Date(value);
    if (typeof value !== "string" || Number.isNaN(date.valueOf())) {
        throw new CommissionClientError(`${label} is missing or invalid.`, "invalid-projection");
    }
    return value;
}

function optionalDate(value, label) {
    return value == null ? null : requiredDate(value, label);
}

function requiredHttpsUrl(value, label) {
    const text = requiredText(value, label);
    try {
        const url = new URL(text);
        if (url.protocol !== "https:") {
            throw new Error();
        }
        return url.href;
    } catch {
        throw new CommissionClientError(`${label} is invalid.`, "invalid-projection");
    }
}

function optionalHttpsUrl(value) {
    return value == null || value === "" ? null : requiredHttpsUrl(value, "Optional URL");
}

function requiredEnum(value, values, label) {
    if (Number.isSafeInteger(value) && value >= 0 && value < values.length) {
        return values[value];
    }
    if (typeof value === "string" && values.includes(value)) {
        return value;
    }
    throw new CommissionClientError(`${label} is missing or invalid.`, "invalid-projection");
}

function statusCode(status) {
    if (status === 401 || status === 403) return "authority-unavailable";
    if (status === 404) return "commission-unavailable";
    if (status === 409) return "commission-conflict";
    if (status === 422) return "command-rejected";
    return "service-error";
}

function statusMessage(status) {
    if (status === 401 || status === 403) return "This browser does not hold valid authority for that action.";
    if (status === 404) return "This commission is unavailable.";
    if (status === 409) return "The commission changed before this action completed. Reload the current brief and try again.";
    if (status === 422) return "The commission cannot accept that action in its current state.";
    return "The commission service could not complete the request.";
}
