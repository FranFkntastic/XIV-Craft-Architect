import {
    CommissionBriefApiClient,
    CommissionClientError,
    LodestoneExistenceClient,
    MEMBERSHIP_REQUEST_NOTE_MAX_LENGTH,
    ParticipantAccessStore,
    PortableClaimAccountStore,
    PortableMembershipRequestStore,
    createCommandAuthorization,
    createParticipantSecret,
    loadPortableCommissionProjection,
    readCapabilityFragment,
    readRememberedProfileAccessKey,
    replaceClaimCapabilityFragment,
    replaceParticipantCapabilityFragment,
    resolveParticipantPreworkChoices
} from "./commission-client.js?v=__COMMISSION_RELEASE__";

const byId = id => document.getElementById(id);
const formatNumber = value => Number(value).toLocaleString();
const formatGil = value => `${Math.round(Number(value)).toLocaleString()}g`;
const formatDate = value => new Date(value).toLocaleString(undefined, {
    year: "numeric",
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit"
});
const formatShortDate = value => new Date(value).toLocaleString(undefined, {
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit"
});

const state = {
    publicId: null,
    client: null,
    lodestone: new LodestoneExistenceClient(),
    store: null,
    accountStore: null,
    capabilities: null,
    access: null,
    account: null,
    accountVerificationError: null,
    signInEnabled: false,
    projection: null,
    projectionStream: null,
    projectionRefreshWaiters: [],
    busy: false,
    selectedLodestone: null,
    membershipStore: null,
    membership: null,
    claimReceipt: null,
    accountClaimRequested: false,
    accountClaim: false,
    claimPriceChange: null
};

const activityLabels = {
    CommissionOpened: "Commission opened",
    ClaimAccepted: "Commission claimed",
    ClaimRejected: "Claim rejected",
    ClaimReleased: "Claim released",
    ClaimRecovered: "Participant access recovered",
    ClaimantCharacterSubmitted: "Character submitted",
    ClaimantCharacterConfirmed: "Identity confirmed",
    ClaimantCharacterRejected: "Identity rejected",
    PaymentPolicyChangeRequested: "Payment change requested",
    PaymentPolicyChangeAccepted: "Payment change accepted",
    PaymentPolicyChangeRefused: "Payment change refused",
    TermsAcknowledged: "Updated terms accepted",
    PaymentClearanceRecorded: "Payment recorded",
    TermsAmended: "Commission terms revised",
    PaymentSentRecorded: "Commissioner marked payment sent",
    PaymentReceivedConfirmed: "Crafter confirmed payment received",
    PaymentAttestationRetracted: "Payment confirmation retracted",
    CompanyMaterialsReady: "Company materials ready",
    CompanyMaterialsReceived: "Company materials received",
    WorkClearanceAchieved: "Work cleared",
    ProgressReported: "Progress reported",
    CommentAdded: "Message",
    DeliveryReadinessDeclared: "Sent for delivery review",
    DeliveryReadinessWithdrawn: "Readiness withdrawn",
    DeliveryReturnedToWork: "Returned to work",
    DeliveryAccepted: "Delivery accepted",
    SettlementRecorded: "Settlement recorded",
    CommissionCanceled: "Commission canceled",
    ClaimResolutionRequired: "Company resolution required",
    CommissionReopened: "Commission reopened",
    DeliveryHandoffRecorded: "Sent for delivery review",
    CommissionClosed: "Commission closed",
    CommissionPublicationRevoked: "Public brief revoked",
    ParticipantRecoveryIssued: "Recovery access issued",
    ParticipantRecoveryRedeemed: "Recovery access redeemed",
    MigratedFromTradeOrder: "Commission imported",
    MigratedTradeOrderHistory: "Earlier history imported"
};

const gateLabels = {
    NotRequired: "Not required",
    Pending: "Pending",
    Satisfied: "Satisfied"
};

function setText(id, value) {
    byId(id).textContent = value ?? "";
}

function element(tag, className = null, text = null) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text != null) node.textContent = text;
    return node;
}

function appendTextRow(target, label, value) {
    const row = element("div", "term-row");
    row.append(element("span", null, label), element("strong", null, value));
    target.append(row);
}

function createButton(label, onClick, className = "button") {
    const control = element("button", className, label);
    control.type = "button";
    control.addEventListener("click", event => {
        Promise.resolve(onClick(event)).catch(caught => {
            showNotice("Action unavailable", caught.message);
        });
    });
    return control;
}

function createField(label, input) {
    const field = element("label", "field");
    field.append(element("span", null, label), input);
    return field;
}

function createInput(type, name, options = {}) {
    const input = document.createElement("input");
    input.type = type;
    input.name = name;
    if (options.required) input.required = true;
    if (options.maxLength) input.maxLength = options.maxLength;
    if (options.min != null) input.min = String(options.min);
    if (options.max != null) input.max = String(options.max);
    if (options.value != null) input.value = String(options.value);
    if (options.placeholder) input.placeholder = options.placeholder;
    if (options.autocomplete) input.autocomplete = options.autocomplete;
    return input;
}

function createTextarea(name, options = {}) {
    const input = document.createElement("textarea");
    input.name = name;
    if (options.required) input.required = true;
    if (options.maxLength) input.maxLength = options.maxLength;
    if (options.placeholder) input.placeholder = options.placeholder;
    return input;
}

function createSelect(name, values) {
    const select = document.createElement("select");
    select.name = name;
    for (const [value, label] of values) {
        const option = document.createElement("option");
        option.value = value;
        option.textContent = label;
        select.append(option);
    }
    return select;
}

function showToast(message) {
    const toast = byId("toast");
    toast.textContent = message;
    toast.classList.add("is-visible");
    window.setTimeout(() => toast.classList.remove("is-visible"), 2200);
}

function showNotice(title, body) {
    setText("noticeTitle", title);
    setText("noticeBody", body);
    byId("notice").hidden = false;
}

function clearNotice() {
    byId("notice").hidden = true;
}

function setBusy(busy) {
    state.busy = busy;
    document.querySelectorAll("button, input, select, textarea").forEach(control => {
        control.disabled = busy || control.dataset.permanentDisabled === "true";
    });
    if (!busy) {
        const waiters = state.projectionRefreshWaiters.splice(0);
        waiters.forEach(resolve => resolve());
    }
}

function showFatal(error) {
    setText("statusChip", "Unavailable");
    setText("messageTitle", "Company commission unavailable");
    setText("messageBody", error instanceof Error
        ? error.message
        : "The canonical brief could not be loaded.");
    byId("briefShell").hidden = true;
    byId("briefMessage").hidden = false;
}

async function load() {
    const publicId = new URLSearchParams(window.location.search).get("id");
    if (!publicId) {
        throw new CommissionClientError("This commission link is incomplete.", "missing-public-id");
    }

    state.publicId = publicId;
    state.accountClaimRequested =
        new URLSearchParams(window.location.search).get("claim") === "account";
    state.accountStore = new PortableClaimAccountStore(publicId);
    state.membershipStore = new PortableMembershipRequestStore(publicId);
    const signInResult = state.accountStore.completeSignIn();
    if (signInResult) {
        state.capabilities = {
            claimCapability: signInResult.claimCapability,
            recoveryCapability: null,
            recoveryGrantId: null,
            bootstrapToken: null,
            participantCapability: null
        };
        if (signInResult.claimCapability) {
            replaceClaimCapabilityFragment(signInResult.claimCapability);
        }
    } else {
        state.capabilities = readCapabilityFragment();
    }
    state.store = new ParticipantAccessStore(publicId);
    try {
        state.access = state.store.load();
    } catch (caught) {
        const canReplaceDamagedAccess = caught.code === "invalid-saved-access" &&
            Boolean(
                state.capabilities.claimCapability ||
                state.capabilities.recoveryCapability ||
                state.capabilities.bootstrapToken ||
                state.capabilities.participantCapability);
        if (!canReplaceDamagedAccess) throw caught;
        state.store.discard();
        state.access = null;
    }
    state.client = new CommissionBriefApiClient(publicId);
    const savedAccount = signInResult?.account ?? state.accountStore.loadAccount();
    if (savedAccount) {
        try {
            state.account = await verifyPortableAccount(savedAccount);
        } catch (caught) {
            state.account = null;
            if (caught?.status === 401 || caught?.status === 403) {
                state.accountStore.discardAccount();
            } else {
                state.accountVerificationError = caught?.message ??
                    "Discord account verification is temporarily unavailable.";
            }
        }
    }
    await resolveAccountClaim();
    if (!state.account) {
        try {
            state.signInEnabled = Boolean(
                (await state.client.loadDiscordSignInStatus()).enabled);
        } catch {
            state.signInEnabled = false;
        }
    }
    if (state.capabilities.bootstrapToken) {
        state.access = state.store.beginAuthorityExchange("bootstrap", {});
        await state.client.exchangeDiscordBootstrap(
            state.capabilities.bootstrapToken,
            state.access.participantSecret);
    }
    const loaded = await loadPortableCommissionProjection(
        state.client,
        state.capabilities,
        state.access);
    state.projection = loaded.projection;
    state.capabilities.participantCapability = loaded.participantCapability;
    if (loaded.discardSavedAccess) {
        console.warn("[Commission] saved_participant_revoked: showing the public commission.");
        state.store.discard();
        state.access = null;
    }
    if (state.projection.kind !== "participant" &&
        state.access?.pending?.kind === "claim" &&
        state.access.pending.payload.termsVersion < state.projection.public.terms.version) {
        console.warn("[Commission] stale_pending_claim: saved claim terms were superseded.");
        state.store.discard();
        state.membershipStore.discard();
        state.access = null;
    }

    if (state.projection.public.publicBriefId !== publicId) {
        throw new CommissionClientError(
            "The commission service returned a different public brief.",
            "public-id-mismatch");
    }
    if (state.projection.kind === "participant") {
        if (state.capabilities.participantCapability) {
            state.access = adoptParticipantSecret(
                state.capabilities.participantCapability,
                state.projection);
        } else if (state.access?.pending) {
            state.store.completeAuthorityExchange(state.access);
            state.access = state.store.load();
        }
        if (state.access?.participantSecret) {
            replaceParticipantCapabilityFragment(state.access.participantSecret);
        }
        state.capabilities = {
            claimCapability: null,
            recoveryCapability: null,
            recoveryGrantId: null,
            bootstrapToken: null,
            participantCapability: null
        };
    }

    if (state.projection.kind !== "participant" &&
        state.projection.public.isClaimed &&
        !state.capabilities.recoveryCapability) {
        await adoptAccountParticipantAccess();
    }

    await refreshMembershipStanding();
    render();
    byId("briefMessage").hidden = true;
    byId("briefShell").hidden = false;
    const thread = byId("messageThread");
    thread.scrollTop = thread.scrollHeight;
    void resumeMembershipFollowUp();
    if (signInResult?.kind === "error") {
        showNotice(
            "Discord sign-in did not complete",
            discordSignInErrorMessage(signInResult.error));
    } else if (signInResult?.kind === "signin" && state.account) {
        void continueClaimAfterSignIn();
    }
    startProjectionWatch();
}

// Opened from the Crafter hub (`?claim=account`): the signed-in account is the claim
// authority instead of a claim link. The page offers the claim only when the host says
// this account may claim; the claim command re-checks eligibility itself.
async function resolveAccountClaim() {
    state.accountClaim = false;
    if (!state.accountClaimRequested ||
        state.capabilities.claimCapability ||
        state.capabilities.recoveryCapability ||
        state.capabilities.bootstrapToken) {
        return;
    }
    if (!state.account) {
        const accessKey = await readRememberedProfileAccessKey();
        if (accessKey) {
            try {
                state.account = await verifyPortableAccount({ accessKey });
            } catch (caught) {
                console.warn(
                    "[Commission] account_claim_identity_unavailable:",
                    caught?.code,
                    caught?.message);
            }
        }
    }
    if (!state.account) return;
    try {
        state.accountClaim = (await state.client.loadAccountClaimStanding(
            state.account.accessKey)).eligible;
    } catch (caught) {
        console.warn(
            "[Commission] account_claim_standing_unavailable:",
            caught?.code,
            caught?.message);
    }
}

// The claim belongs to the signed-in account on every device: when this browser
// has no participant access but the account holds the claim, install a fresh
// credential silently. Any refusal simply leaves the public view in place.
async function adoptAccountParticipantAccess() {
    // Each install can retire another device's credential once the per-claim cap is
    // reached, so a saved secret is only replaced after the server rejected it.
    if (state.access?.participantSecret) {
        try {
            const saved = await state.client.load(state.access.participantSecret);
            if (saved?.kind === "participant") {
                state.access = adoptParticipantSecret(state.access.participantSecret, saved);
                state.projection = saved;
                return true;
            }
        } catch (caught) {
            if (caught?.status !== 401 && caught?.status !== 403) {
                console.warn(
                    "[Commission] participant_access_check_failed: keeping saved access.",
                    caught?.code,
                    caught?.message);
                return false;
            }
        }
    }
    const accessKeys = [state.account?.accessKey, await readRememberedProfileAccessKey()]
        .filter((key, index, all) => key && all.indexOf(key) === index);
    for (const accessKey of accessKeys) {
        const participantSecret = createParticipantSecret();
        try {
            const projection = await state.client.installParticipantAccess(
                participantSecret,
                accessKey);
            if (projection.kind !== "participant") continue;
            state.access = adoptParticipantSecret(participantSecret, projection);
            state.projection = projection;
            replaceParticipantCapabilityFragment(participantSecret);
            state.capabilities = {
                claimCapability: null,
                recoveryCapability: null,
                recoveryGrantId: null,
                bootstrapToken: null,
                participantCapability: null
            };
            return true;
        } catch (caught) {
            if (caught?.status !== 401 && caught?.status !== 403) {
                console.warn(
                    "[Commission] participant_access_install_failed:",
                    caught?.code,
                    caught?.message);
            }
        }
    }
    return false;
}

// Installs participant access in place of any saved exchange. A pending claim that
// committed may have been folded onto the account's existing crafter, so its saved
// membership request follows the committed claim instead of being discarded.
function adoptParticipantSecret(participantSecret, projection) {
    const pending = state.access?.pending ?? null;
    const access = state.store.adoptParticipantSecret(participantSecret);
    carryMembershipIntent(pending, projection);
    return access;
}

function carryMembershipIntent(pending, projection) {
    const committedCrafterId = projection?.kind === "participant"
        ? projection.claimantCharacter?.claimantCharacterId
        : null;
    const intent = state.membershipStore?.load();
    if (pending?.kind !== "claim" || !committedCrafterId || !intent ||
        intent.claimantCharacterId === committedCrafterId ||
        intent.claimantCharacterId !== pending.payload?.claimantCharacter?.claimantCharacterId) {
        return;
    }
    try {
        state.membershipStore.save(
            {
                companyId: intent.companyId,
                accountProfileId: intent.accountProfileId,
                claimantCharacterId: committedCrafterId
            },
            intent.requestNote,
            intent.state,
            intent.error);
    } catch (caught) {
        console.warn("[Commission] membership_intent_carry_failed:", caught?.code, caught?.message);
    }
}

// Discord sign-in returns here with the exact claim intent preserved: continue the
// saved claim, or open the claim form, without another click.
async function continueClaimAfterSignIn() {
    if (state.projection.kind === "participant" ||
        state.projection.public.isClaimed ||
        !canClaim()) {
        return;
    }
    try {
        if (state.access?.pending?.kind === "claim") {
            await retryClaim();
        } else {
            openClaimForm();
        }
    } catch (caught) {
        showNotice("Claim unavailable", caught.message);
    }
}

async function verifyPortableAccount(savedAccount) {
    const identity = await state.client.loadDiscordIdentity(savedAccount.accessKey);
    if (!identity.enabled || !identity.linked || !identity.displayName) {
        throw new CommissionClientError(
            "The signed-in account does not have a verified Discord identity.",
            "verified-discord-identity-required",
            403);
    }
    return {
        accessKey: savedAccount.accessKey,
        displayName: identity.displayName,
        linkedAt: identity.linkedAt ?? null
    };
}

async function retryPortableAccountVerification() {
    const savedAccount = state.accountStore.loadAccount();
    if (!savedAccount) {
        state.accountVerificationError = null;
        render();
        return;
    }
    setBusy(true);
    try {
        state.account = await verifyPortableAccount(savedAccount);
        state.accountVerificationError = null;
        await refreshMembershipStanding();
        render();
        showToast("Discord account verified");
    } catch (caught) {
        state.accountVerificationError = caught?.message ??
            "Discord account verification is temporarily unavailable.";
        if (caught?.status === 401 || caught?.status === 403) {
            state.accountStore.discardAccount();
            state.accountVerificationError = null;
            try {
                state.signInEnabled = Boolean(
                    (await state.client.loadDiscordSignInStatus()).enabled);
            } catch {
                state.signInEnabled = false;
            }
            render();
            showNotice(
                "Discord sign-in expired",
                "The saved account credential was rejected. Your commission claim is intact; sign in again to verify it.");
        } else {
            showNotice("Discord verification unavailable", state.accountVerificationError);
        }
    } finally {
        setBusy(false);
    }
}

async function reloadProjection(successMessage = null) {
    state.access = state.store.load();
    state.projection = await state.client.load(state.access?.participantSecret ?? null);
    render();
    if (successMessage) showToast(successMessage);
}

function startProjectionWatch() {
    state.projectionStream?.stop();
    state.projectionStream = state.client.watch(
        state.projection?.kind === "participant"
            ? state.access?.participantSecret ?? null
            : null,
        state.projection?.projectionTag ?? null,
        refreshProjectionFromStream,
        (connected, message) => {
            if (!connected && message?.includes("authority is no longer available")) {
                void refreshProjectionFromStream(null, true);
            }
        });
}

async function refreshProjectionFromStream(expectedTag = null, authorityChanged = false) {
    await waitUntilProjectionRefreshIsSafe();

    state.access = state.store.load();
    let next;
    try {
        next = await state.client.load(state.access?.participantSecret ?? null);
    } catch (caught) {
        if (!authorityChanged || caught?.status !== 401) throw caught;
        next = await state.client.load();
    }

    state.projection = next;
    render();
    if (authorityChanged && next.kind === "public") {
        startProjectionWatch();
    }
    return next.projectionTag;
}

async function waitUntilProjectionRefreshIsSafe() {
    while (true) {
        if (state.busy) {
            await new Promise(resolve => state.projectionRefreshWaiters.push(resolve));
            continue;
        }

        const active = document.activeElement;
        const editing = active instanceof HTMLElement &&
            active.matches("input, textarea, select") &&
            Boolean(active.closest("form"));
        // Rendering never touches the message draft, so replies keep arriving while
        // the crafter types, unless an action form is open (rendering would reset it).
        const composingMessage = active?.id === "commentText" && byId("nextStepForm").hidden;
        if (!editing || composingMessage) {
            return;
        }

        await new Promise(resolve => active.addEventListener("blur", resolve, { once: true }));
    }
}

function render() {
    clearNotice();
    const projection = state.projection;
    const brief = projection.public;
    const terms = brief.terms;

    document.title = `${brief.title} — Company Commission`;
    setText("statusChip", formatStatus(projection));
    setText(
        "briefIdentity",
        `${brief.companyDisplayName} · Commission ${brief.reference} · Terms v${terms.version}`);
    setText("briefTitle", brief.title);
    setText("briefSubtitle", buildSubtitle(projection));
    setText("totalPayment", formatGil(terms.payment.total));

    if (brief.isTestFixture) {
        showNotice(
            "TEST COMMISSION - CLAIMING DISABLED",
            "This visible commission exists only for workflow and timeline verification. No crafter can claim it.");
    }

    renderClaimReceipt();
    renderNextStep();
    renderGates();
    renderOutputs();
    renderMaterials();
    renderTerms();
    renderAccess();
    renderActivity();
    renderTermsReview();
    renderMessages();
}

function buildSubtitle(projection) {
    if (projection.kind === "participant" && projection.claimantCharacter) {
        const crafter = projection.claimantCharacter;
        return `${crafter.characterName} · ${crafter.homeWorld} · ${formatDeliveryInstructions(projection.public.terms.deliveryInstructions)}`;
    }
    return formatDeliveryInstructions(projection.public.terms.deliveryInstructions);
}

function formatStatus(projection) {
    const brief = projection.public;
    if (brief.isTestFixture) return "TEST - NOT CLAIMABLE";
    if (brief.viewState === "Revoked") return "REVOKED";
    if (brief.requiresManualResolution || brief.status === "ResolutionRequired") {
        return "COMPANY RESOLUTION REQUIRED";
    }
    if (brief.status === "Canceled") return "CANCELED";
    if (brief.closed) return "COMPLETED";
    if (brief.status === "Completed") return "DELIVERY ACCEPTED";
    if (requiresTermsAcknowledgement(projection)) return "TERMS REVIEW REQUIRED";
    if (brief.status === "AwaitingDelivery") return "AWAITING DELIVERY REVIEW";
    if (brief.status === "InProgress") return "CRAFTING";
    if (!brief.isClaimed) return "OPEN - ONE CLAIM SLOT";
    if (brief.gates.identity === "Pending") return "CLAIMED - IDENTITY REVIEW";
    return brief.clearedToWork ? "CRAFTING" : "ASSIGNED - PRE-WORK";
}

function renderNextStep() {
    const next = resolveNextStep();
    const container = byId("nextStep");
    container.className = `next-step ${next.tone ? `is-${next.tone}` : ""}`.trim();
    setText("nextStepTitle", next.title);
    setText("nextStepBody", next.body);

    const actions = byId("nextStepActions");
    actions.replaceChildren();
    const form = byId("nextStepForm");
    form.replaceChildren();
    form.hidden = true;
    for (const action of next.actions ?? []) {
        actions.append(createButton(
            action.label,
            action.run,
            action.primary ? "button primary" : "button"));
    }
}

function resolveNextStep() {
    const projection = state.projection;
    const brief = projection.public;
    const pending = state.access?.pending;

    if (brief.isTestFixture) {
        return {
            title: "Test commission - no action required",
            body: "This fixture exercises the commission timeline and Discord projection. Claiming is disabled by the commission service.",
            tone: "blocked"
        };
    }
    if (brief.viewState !== "Published") {
        return {
            title: brief.viewState === "Revoked" ? "This public brief was revoked" : "This commission is not open",
            body: "No claim or participant command is available from this view.",
            tone: "blocked"
        };
    }
    if (brief.requiresManualResolution || brief.status === "ResolutionRequired") {
        return {
            title: "Company resolution required",
            body: "The participant withdrew after work or an exchange began. Public claiming is paused while the company reconciles the commission.",
            tone: "blocked"
        };
    }
    if (brief.status === "Completed" && projection.kind === "participant") {
        const settlement = projection.settlementPayment;
        if (brief.settlementState === "Pending" && !settlement?.crafterReceived) {
            return {
                title: "Confirm final payment",
                body: `Confirm receipt of ${formatGil(brief.terms.payment.total)} against terms v${brief.terms.version}. Settlement completes only after both parties attest.`,
                tone: "waiting",
                actions: [{
                    label: `I received ${formatGil(brief.terms.payment.total)}`,
                    primary: true,
                    run: openSettlementReceiptForm
                }]
            };
        }
        if (brief.settlementState === "Pending") {
            return {
                title: "Waiting for commissioner confirmation",
                body: "You confirmed receipt of the final payment. Settlement completes when the commissioner records the same exchange.",
                tone: "waiting",
                actions: [{
                    label: "Retract my confirmation",
                    run: openSettlementRetractionForm
                }]
            };
        }
        if (brief.settlementState === "Satisfied") {
            return {
                title: "Commission complete",
                body: "Delivery and the two-party settlement confirmation are complete.",
                tone: "blocked",
                actions: settlement?.crafterReceived ? [{
                    label: "Correct my receipt confirmation",
                    run: openSettlementRetractionForm
                }] : []
            };
        }
    }
    if (brief.closed || brief.status === "Canceled" || brief.status === "Completed") {
        return {
            title: brief.status === "Canceled"
                ? "Commission canceled"
                : brief.closed
                    ? "Commission complete"
                    : "Delivery accepted",
            body: brief.status === "Canceled"
                ? "No further work can be reported."
                : brief.closed
                    ? "Delivery and settlement are complete. The accepted terms remain available for reference."
                    : "The commissioner accepted delivery. Financial settlement remains separate, and ordinary crafter actions are now locked.",
            tone: "blocked"
        };
    }
    if (!brief.isClaimed) {
        if (!canClaim()) {
            return {
                title: "Open for one crafter",
                body: "This stable public link is view-only. Use the company's claim link to reserve the commission.",
                tone: "waiting"
            };
        }
        if (state.claimPriceChange &&
            pending?.kind === "claim" &&
            pending.commandId === state.claimPriceChange.commandId) {
            return resolveClaimPriceChangeStep();
        }
        if (!state.account && state.accountVerificationError) {
            return {
                title: "Verify Discord to continue",
                body: "Your sign-in and exact claim are saved, but Discord account verification is temporarily unavailable.",
                tone: "waiting",
                actions: [{
                    label: "Try verification again",
                    primary: true,
                    run: retryPortableAccountVerification
                }]
            };
        }
        if (!state.account && pending?.kind === "claim") {
            if (state.signInEnabled) {
                return {
                    title: "Sign in with Discord to finish your claim",
                    body: "Your exact claim is still saved. Sign in with Discord and Craft Architect will finish it without asking you to recreate anything.",
                    actions: [{
                        label: "Continue with Discord",
                        primary: true,
                        run: startDiscordClaimSignIn
                    }]
                };
            }
            return {
                title: "Discord verification is unavailable",
                body: "Your exact claim is still saved. Discord sign-in is not available right now, so no claim was submitted or downgraded.",
                tone: "waiting"
            };
        }
        if (pending?.kind === "claim") {
            return {
                title: "A saved claim is ready to retry",
                body: "Your claim may not have gone through. Retry to finish it — you won't create a duplicate claim.",
                tone: "waiting",
                actions: [{
                    label: "Retry saved claim",
                    primary: true,
                    run: retryClaim
                }]
            };
        }
        if (!state.account && state.signInEnabled) {
            return {
                title: "Sign in with Discord to claim",
                body: "Discord sign-in proves which account is claiming. You will choose one Lodestone character after returning here.",
                actions: [{
                    label: "Continue with Discord",
                    primary: true,
                    run: startDiscordClaimSignIn
                }]
            };
        }
        if (!state.account) {
            return {
                title: "Discord sign-in is unavailable",
                body: "Claiming needs a Discord sign-in, which is not available right now. Nothing was submitted.",
                tone: "waiting"
            };
        }
        return {
            title: "Claim this commission",
            body: `${state.account.displayName} is verified through Discord. Choose one exact Lodestone character for commissioner confirmation.`,
            actions: [{
                label: "Choose character",
                primary: true,
                run: () => openClaimForm()
            }]
        };
    }
    if (projection.kind !== "participant") {
        if (state.capabilities.recoveryCapability) {
            return {
                title: "Restore participant access",
                body: "This recovery link can reissue browser authority without changing the claim, assignment, progress, or public URL.",
                tone: "waiting",
                actions: [{
                    label: pending?.kind === "recover" ? "Retry recovery" : "Restore this browser",
                    primary: true,
                    run: recoverAccess
                }]
            };
        }
        if (!state.account && state.signInEnabled) {
            return {
                title: "Commission assigned",
                body: "If this is your commission, sign in with Discord to open your workspace.",
                tone: "waiting",
                actions: [{
                    label: "Continue with Discord",
                    primary: true,
                    run: startDiscordClaimSignIn
                }]
            };
        }
        return {
            title: "Commission assigned",
            body: "This commission has an assigned crafter.",
            tone: "blocked"
        };
    }

    if (requiresTermsAcknowledgement(projection)) {
        return {
            title: `Accept updated terms v${brief.terms.version}`,
            body: "The terms were revised. Review the recorded changes in Commission terms before accepting the current version.",
            tone: "waiting",
            actions: [{
                label: "Accept current terms",
                primary: true,
                run: acknowledgeTerms
            }]
        };
    }
    if (brief.gates.identity === "Pending") {
        return {
            title: "Waiting for identity confirmation",
            body: "Lodestone proves that the character exists; the commissioner must still confirm that the Discord account and character belong together.",
            tone: "waiting"
        };
    }
    const prework = resolveParticipantPreworkChoices(projection);
    if (prework.paymentPending || prework.materialsPending) {
        const bothPending = prework.paymentPending && prework.materialsPending;
        const paymentConfirmed = Boolean(projection.payment?.crafterReceived);
        const title = bothPending
            ? "Complete the remaining start requirements"
            : prework.paymentPending
                ? paymentConfirmed
                    ? "Waiting for commissioner confirmation"
                    : "Confirm advance payment"
                : prework.materialsReady
                    ? "Confirm the complete material bundle"
                    : "Waiting for company materials";
        const body = bothPending
            ? "Payment and complete material handoff can be confirmed in either order. Crafting begins when both are complete."
            : prework.paymentPending
                ? paymentConfirmed
                    ? "You confirmed receipt. Work unlocks when the commissioner records that the same advance payment was sent."
                    : `Confirm receipt of ${formatGil(brief.terms.payment.total)} against terms v${brief.terms.version}. Work unlocks only after both parties record the same exchange.`
                : prework.materialsReady
                    ? "The commissioner marked every promised quantity ready. Confirm receipt only after the complete bundle has been handed over."
                    : "The commissioner must mark the complete promised bundle ready before you can acknowledge receipt.";
        return {
            title,
            body,
            tone: "waiting",
            actions: prework.choices.map(createPreworkAction)
        };
    }
    if (!brief.clearedToWork) {
        return {
            title: "Work is not cleared",
            body: "The commission service has not satisfied every applicable pre-work gate. Work commands remain blocked.",
            tone: "blocked"
        };
    }
    if (brief.deliveryReadiness.isReady) {
        return {
            title: "Complete delivery is ready",
            body: "The commissioner can now review and accept the completed delivery.",
            actions: [
                {
                    label: "Sent for review",
                    primary: true,
                    run: openDeliveryHandoffForm
                }
            ]
        };
    }
    return {
        title: "Report item-level progress",
        body: "Work is cleared. Record completed quantities directly against each requested output.",
        actions: [{
            label: "Focus progress",
            primary: true,
            run: focusProgress
        }]
    };
}

async function startDiscordClaimSignIn() {
    // Without a claim capability this signs in to reach an existing claim.
    state.accountStore.beginSignIn(state.capabilities.claimCapability ?? null);
    const returnPath = `${window.location.pathname}?id=${encodeURIComponent(state.publicId)}` +
        (state.accountClaimRequested ? "&claim=account" : "");
    const authorizationUrl = await state.client.startDiscordSignIn(returnPath);
    window.location.assign(authorizationUrl);
}

function discordSignInErrorMessage(code) {
    if (code === "expired-state") return "Discord sign-in expired. Start it again from this claim.";
    if (code === "replayed-state") return "That Discord sign-in was already used. Start a fresh sign-in from this claim.";
    if (code === "inactive-profile") return "This Craft Architect account is unavailable.";
    if (code === "link-conflict") return "That Discord identity is already linked to another Craft Architect account.";
    return "Discord did not complete the sign-in. Your claim link is still available; try again when ready.";
}

function focusProgress() {
    const form = byId("progressForm");
    form.scrollIntoView({ behavior: "smooth", block: "center" });
    form.querySelector("input:not([disabled])")?.focus({ preventScroll: true });
}

function createPreworkAction(choice) {
    switch (choice) {
        case "confirm-advance-payment":
            return {
                label: `I received ${formatGil(state.projection.public.terms.payment.total)}`,
                primary: true,
                run: openPaymentReceiptForm
            };
        case "acknowledge-company-materials":
            return {
                label: "I received the complete material bundle",
                primary: true,
                run: acknowledgeMaterials
            };
        case "request-payment-schedule-change":
            return { label: "Request schedule change", run: openPaymentRequestForm };
        case "retract-advance-payment-confirmation":
            return { label: "Retract my confirmation", run: openPaymentRetractionForm };
        default:
            throw new Error(`Unknown pre-work choice: ${choice}`);
    }
}

function requiresTermsAcknowledgement(projection) {
    return projection.kind === "participant" &&
        projection.participantAcknowledgedTermsVersion !== projection.public.terms.version;
}

function areCompanyMaterialsReady(projection) {
    return projection.companyMaterialsReadyForHandoff;
}

function latestActivityRevision(projection, kind) {
    return projection.activity
        .filter(item => item.kind === kind)
        .reduce((latest, item) => Math.max(latest, item.commissionRevision), 0);
}

function canUseActiveParticipantMutations(projection) {
    const brief = projection.public;
    return projection.kind === "participant" &&
        brief.viewState === "Published" &&
        !brief.closed &&
        brief.status !== "Canceled" &&
        brief.status !== "ResolutionRequired" &&
        brief.status !== "Completed";
}

// Final-payment settlement happens after delivery is accepted (status Completed), when
// ordinary participant changes are closed; the host requires exactly that state.
const SETTLEMENT_COMMANDS = new Set(["confirm-settlement-received", "retract-settlement"]);

function canUseSettlementCommands(projection) {
    const brief = projection.public;
    return projection.kind === "participant" &&
        brief.viewState === "Published" &&
        brief.status === "Completed";
}

function canReleaseBeforeWork(projection) {
    const brief = projection.public;
    return canUseActiveParticipantMutations(projection) &&
        brief.status === "Assigned" &&
        brief.gates.payment !== "Satisfied" &&
        !projection.payment?.commissionerSent &&
        !projection.payment?.crafterReceived &&
        brief.gates.companyMaterials !== "Satisfied" &&
        !areCompanyMaterialsReady(projection) &&
        brief.outputProgress.every(progress =>
            progress.completedQuantity === 0 &&
            progress.acceptedQuantity === 0);
}

function renderGates() {
    const projection = state.projection;
    const brief = projection.public;
    setText(
        "clearanceSummary",
        brief.clearedToWork ? "All prerequisites satisfied" : "Work commands remain locked");
    const target = byId("gates");
    target.replaceChildren();
    target.append(
        createGate("Identity", brief.gates.identity, identityGateDetail(brief)),
        createGate("Payment", brief.gates.payment, paymentGateDetail(projection)),
        createGate("Company materials", brief.gates.companyMaterials, materialGateDetail(brief))
    );
}

function createGate(label, gateState, detail) {
    const gate = element("div", `gate is-${gateState.replace(/([a-z])([A-Z])/g, "$1-$2").toLowerCase()}`);
    gate.append(
        element("span", null, label),
        element("strong", null, gateLabels[gateState]),
        element("small", null, detail)
    );
    return gate;
}

function identityGateDetail(brief) {
    if (brief.gates.identity === "Satisfied") {
        return "Character existence and account ownership are confirmed.";
    }
    if (!brief.isClaimed) return "Satisfied after claim and commissioner identity review.";
    return "Lodestone existence is separate from commissioner ownership confirmation.";
}

function paymentGateDetail(projection) {
    const brief = projection.public;
    const schedule = formatPaymentSchedule(brief.terms.payment.schedule);
    if (brief.gates.payment === "NotRequired") {
        return `${schedule}; no advance payment gate applies.`;
    }
    if (brief.gates.payment === "Satisfied") {
        return "Commissioner and crafter both confirmed the same terms-version payment.";
    }
    const count = projection.payment
        ? Number(Boolean(projection.payment.commissionerSent)) +
            Number(Boolean(projection.payment.crafterReceived))
        : 0;
    return `${schedule}; ${count} of 2 party confirmations recorded.`;
}

function materialGateDetail(brief) {
    const count = brief.terms.materials.filter(item => item.responsibility === "Provided").length;
    if (brief.gates.companyMaterials === "NotRequired") {
        return "The company has no promised material bundle.";
    }
    if (brief.gates.companyMaterials === "Satisfied") {
        return `The complete ${count}-line promised bundle was acknowledged.`;
    }
    return "Every promised company-provided quantity must be received together.";
}

function renderOutputs() {
    const projection = state.projection;
    const brief = projection.public;
    const canEdit = canUseActiveParticipantMutations(projection) &&
        brief.clearedToWork &&
        !requiresTermsAcknowledgement(projection) &&
        !brief.deliveryReadiness.isReady;
    const progressByLine = new Map(brief.outputProgress.map(item => [item.lineId, item]));
    const target = byId("outputs");
    target.replaceChildren();

    for (const output of brief.terms.outputs) {
        const progress = progressByLine.get(output.lineId) ?? null;
        const row = element("div", "output-grid output-row");
        const identity = element("div", "output-identity");
        const percent = progress
            ? Math.min(100, progress.completedQuantity / output.requiredQuantity * 100)
            : 0;
        const meter = element("div", "progress-meter");
        const fill = element("span");
        fill.style.width = `${percent}%`;
        identity.append(
            element("strong", null, output.name),
            element("small", null, progress
                ? `Updated ${formatShortDate(progress.updatedAtUtc)}`
                : "No progress reported"),
            meter
        );
        meter.append(fill);

        const required = element(
            "span",
            "output-required",
            `${formatNumber(output.requiredQuantity)}${output.mustBeHq ? " HQ" : ""}`);
        const completed = renderProgressQuantity(
            "completed",
            output,
            progress?.completedQuantity ?? null,
            canEdit);
        row.append(identity, required, completed);
        target.append(row);
    }

    byId("progressActions").hidden = !canEdit;
}

function renderProgressQuantity(kind, output, value, canEdit) {
    const wrapper = element("div", "output-completed");
    if (!canEdit) {
        wrapper.textContent = value == null ? "—" : formatNumber(value);
        return wrapper;
    }
    const label = element(
        "label",
        "sr-only",
        `Completed ${output.name}`);
    const inputId = `progress-${kind}-${output.lineId}`;
    const input = createInput("number", `${kind}-${output.lineId}`, {
        min: 0,
        max: output.requiredQuantity,
        value: value ?? 0,
        required: true
    });
    label.htmlFor = inputId;
    input.id = inputId;
    input.className = "quantity-input";
    input.dataset.lineId = output.lineId;
    input.dataset.itemId = String(output.itemId);
    input.dataset.kind = kind;
    wrapper.append(label, input);
    return wrapper;
}

function renderMaterials() {
    const projection = state.projection;
    const brief = projection.public;
    const provided = brief.terms.materials.filter(item => item.responsibility === "Provided");
    const crafter = brief.terms.materials.filter(item => item.responsibility === "Crafter");
    setText("materialTermsVersion", `Accepted terms v${brief.terms.version}`);
    setText(
        "companyMaterialSummary",
        provided.length
            ? "The full promised bundle must be acknowledged together."
            : "The company is not providing materials.");
    renderMaterialList("companyMaterials", provided, true);
    renderMaterialList("crafterMaterials", crafter, false);

    const acknowledge = byId("acknowledgeMaterials");
    acknowledge.hidden = !(canUseActiveParticipantMutations(projection) &&
        brief.gates.companyMaterials === "Pending" &&
        areCompanyMaterialsReady(projection));
    acknowledge.onclick = acknowledge.hidden ? null : acknowledgeMaterials;
}

function renderMaterialList(targetId, materials, companyProvides) {
    const target = byId(targetId);
    target.replaceChildren();
    if (!materials.length) {
        target.append(element(
            "p",
            "empty-row",
            companyProvides
                ? "No company-provided materials."
                : "No crafter-procured materials."));
        return;
    }

    for (const material of materials) {
        const row = element("div", "material-row");
        const identity = element("div", "material-identity");
        identity.append(
            element("strong", null, material.name),
            element(
                "small",
                null,
                `${material.requiresHq ? "HQ required" : "NQ accepted"} · ${formatGil(material.unitCost)} each`)
        );
        row.append(
            identity,
            element("span", "material-quantity", `×${formatNumber(material.quantity)}`),
            element(
                "strong",
                "material-total",
                companyProvides ? `${formatGil(material.totalCost)} value` : formatGil(material.totalCost))
        );
        target.append(row);
    }
}

function renderTerms() {
    const brief = state.projection.public;
    const terms = brief.terms;
    setText("termsVersion", `v${terms.version}`);
    const target = byId("terms");
    target.replaceChildren();
    appendTextRow(target, "Payment", formatPaymentSchedule(terms.payment.schedule));
    appendTextRow(target, "Material reimbursement", formatGil(terms.payment.materialReimbursement));
    if (terms.payment.historicalAmount > 0) {
        appendTextRow(target, "Historical payment", formatGil(terms.payment.historicalAmount));
    }
    if (terms.payment.craftLabor > 0) {
        appendTextRow(target, "Craft labor", formatGil(terms.payment.craftLabor));
    }
    if (terms.payment.craftSynthCount > 0 && terms.payment.gilPerSynth > 0) {
        appendTextRow(
            target,
            "Labor basis",
            `${formatNumber(terms.payment.craftSynthCount)} synths x ${formatGil(terms.payment.gilPerSynth)}`);
    }
    appendTextRow(target, "Total", formatGil(terms.payment.total));
    appendTextRow(target, "Settlement", formatWords(brief.settlementState));
    if (state.projection.settlementPayment &&
        (brief.settlementState === "Pending" ||
         state.projection.settlementPayment.confirmationCount > 0)) {
        const settlement = state.projection.settlementPayment;
        appendTextRow(
            target,
            "Final payment confirmations",
            `${Number(Boolean(settlement.commissionerSent)) + Number(Boolean(settlement.crafterReceived))} of 2`);
    }
    appendTextRow(target, "Reference", brief.reference);

    const detail = byId("termsDetail");
    detail.replaceChildren();
    detail.append(
        element("span", null, `Delivery: ${formatDeliveryInstructions(terms.deliveryInstructions)}`),
        element("span", null, `Payment contract: ${terms.payment.contractLabel}`),
        element(
            "span",
            null,
            `Evidence: ${formatCostBasis(terms.pricingEvidence.costBasis)}; ${terms.pricingEvidence.marketScope}; ${terms.pricingEvidence.location}; captured ${formatDate(terms.pricingEvidence.capturedAtUtc)}.`)
    );
    if (terms.payment.customTerms) {
        detail.append(element("span", null, `Custom payment terms: ${terms.payment.customTerms}`));
    }
    if (terms.contactInstructions) {
        detail.append(element("span", null, `Contact: ${terms.contactInstructions}`));
    }

    const paymentActions = byId("paymentActions");
    paymentActions.replaceChildren();
    const canRequestWhileIdentityWaits = canUseActiveParticipantMutations(state.projection) &&
        brief.gates.identity === "Pending" &&
        brief.gates.payment === "Pending" &&
        !brief.clearedToWork;
    paymentActions.hidden = !canRequestWhileIdentityWaits;
    if (canRequestWhileIdentityWaits) {
        paymentActions.append(createButton(
            "Request schedule change",
            openPaymentRequestForm));
    }
}

function renderAccess() {
    const projection = state.projection;
    const accessNote = byId("accessNote");
    const actions = byId("accessActions");
    accessNote.replaceChildren();
    actions.replaceChildren();

    if (projection.kind === "participant") {
        const canMutate = canUseActiveParticipantMutations(projection);
        // A claim bound to a Discord account opens on any device through sign-in; the
        // private workspace link only matters for claims made before that.
        const linkBound = !projection.claimAccountEvidence;
        setText("accessState", canMutate ? "Can update order" : "Reference only");
        accessNote.append(
            element(
                "strong",
                null,
                canMutate
                    ? (linkBound
                        ? "This private workspace can update the commission."
                        : "You can update this commission.")
                    : "This participant access is retained for reference."));
        if (!canMutate) {
            accessNote.append(element(
                "small",
                null,
                "Canceled and fulfilled commissions do not accept ordinary participant mutations."));
        } else if (linkBound) {
            accessNote.append(element(
                "small",
                null,
                "This private workspace link stays valid while your participant access is active. Keep it private: anyone holding it can act as you."));
        }
        if (projection.claimantCharacter) {
            const crafter = projection.claimantCharacter;
            accessNote.append(element(
                "small",
                null,
                `${crafter.characterName} · ${crafter.homeWorld} · Discord: ${projection.claimAccountEvidence?.discordDisplayNameSnapshot ?? "Account not recorded"}`));
        }
        if (projection.claimAccountEvidence) {
            const account = projection.claimAccountEvidence;
            accessNote.append(
                element(
                    "small",
                    null,
                    `Discord verified: ${account.discordDisplayNameSnapshot} · User ID ${account.discordUserId}`));
        }
        if (linkBound && state.access?.participantSecret) {
            actions.append(createButton(
                "Copy private workspace link",
                copyPrivateWorkspaceLink));
        }
        if (canMutate) {
            actions.append(createButton(
                canReleaseBeforeWork(projection)
                    ? "Release commission"
                    : "Withdraw from commission",
                openReleaseForm,
                "button danger"));
        }
        return;
    }

    if (canClaim()) {
        setText("accessState", "Can claim");
        accessNote.append(
            element(
                "strong",
                null,
                state.capabilities.claimCapability
                    ? "This link lets you claim the commission."
                    : "Your account can claim this commission."));
        return;
    }
    setText("accessState", "View only");
    accessNote.append(
        element("strong", null, "This stable public link cannot mutate the commission."),
        element(
            "small",
            null,
            state.projection.public.isClaimed
                ? "Open the private workspace link from your browser history or bookmarks, or use your signed-in company workspace."
                : "A separate claim-capable link is required to reserve the one active claim slot.")
    );
}

async function copyPrivateWorkspaceLink() {
    const secret = state.access?.participantSecret;
    if (!secret) {
        throw new CommissionClientError(
            "This browser does not hold participant access.",
            "participant-authority-missing");
    }

    replaceParticipantCapabilityFragment(secret);
    if (!navigator.clipboard?.writeText) {
        throw new CommissionClientError(
            "Clipboard access is unavailable. Copy the private URL from the address bar.",
            "clipboard-unavailable");
    }
    await navigator.clipboard.writeText(window.location.href);
    showToast("Private workspace link copied");
}

function renderActivity() {
    const target = byId("activity");
    target.replaceChildren();
    if (state.projection.kind !== "participant") {
        target.append(element(
            "p",
            "empty-row",
            "Operational activity is available only to the authorized participant and company operators."));
        return;
    }
    if (!state.projection.activity.length) {
        target.append(element("p", "empty-row", "No operational activity has been recorded."));
        return;
    }

    for (const item of [...state.projection.activity].sort(
        (left, right) => right.commissionRevision - left.commissionRevision)) {
        const event = element("div", "event");
        const detail = element("div");
        detail.append(
            element("strong", null, activityLabels[item.kind] ?? formatWords(item.kind)),
            element(
                "span",
                null,
                `${item.actorDisplayName ?? formatWords(item.actorKind)} · terms v${item.termsVersion}`)
        );
        // Message bodies live in the Messages thread; the history keeps the event itself.
        if (item.comment && item.kind !== "CommentAdded") {
            detail.append(element("p", null, item.comment));
        }
        event.append(element("time", null, formatShortDate(item.createdAtUtc)), detail);
        target.append(event);
    }
}

function renderTermsReview() {
    const target = byId("termsReview");
    const projection = state.projection;
    const sameCommission = target.getAttribute("data-commission-id") === projection.public?.commissionId;
    const openStates = new Map(sameCommission
        ? [...target.querySelectorAll("details[data-terms-key]")].map(node => [node.getAttribute("data-terms-key"), node.open])
        : []);
    const selectedVersion = sameCommission ? target.querySelector("select")?.value : null;
    target.replaceChildren();
    target.setAttribute("data-commission-id", projection.public?.commissionId ?? "");
    target.hidden = projection.kind !== "participant";
    if (target.hidden) return;
    target.append(element("h3", null, "Terms revisions"));
    if (projection.termsComparisons == null) {
        target.append(element("p", "empty-row", "This host did not provide historical comparisons. Only the published current terms are available; no prior terms have been inferred."));
        return;
    }
    for (const diff of [...projection.termsComparisons].reverse()) {
        const details = element("details", "terms-detail");
        const key = `revision-${diff.beforeVersion}-${diff.afterVersion}`;
        details.setAttribute("data-terms-key", key);
        details.open = openStates.get(key) ?? (diff.afterVersion === projection.public.terms.version);
        details.append(element("summary", null, `What changed · v${diff.beforeVersion} → v${diff.afterVersion}`));
        if (!diff.available) {
            details.append(element("p", null, diff.unavailableReason));
        } else {
            for (const row of diff.changes) {
                details.append(element("p", null, `${row.term}: ${row.before} → ${row.after}`));
            }
            const total = diff.payment.find(row => row.component === "Total");
            if (total) {
                const delta = total.after - total.before;
                details.append(element("strong", null, delta === 0 ? "Total payment unchanged" :
                    `Payment ${delta > 0 ? "increased" : "decreased"} by ${Math.abs(delta).toLocaleString()} gil`));
            }
            const breakdown = element("details", "terms-detail");
            breakdown.setAttribute("data-terms-key", key + "-payment");
            breakdown.open = openStates.get(key + "-payment") ?? false;
            breakdown.append(element("summary", null, "Payment breakdown"));
            for (const row of diff.payment) breakdown.append(element("p", null,
                `${row.component}: ${row.before.toLocaleString()} → ${row.after.toLocaleString()} gil (${row.after === row.before ? "Unchanged" : (row.after > row.before ? "+" : "") + (row.after - row.before).toLocaleString()})`));
            details.append(breakdown);
            if (total && (diff.payment.filter(row => row.component !== "Total").reduce((sum, row) => sum + row.before, 0) !== total.before ||
                diff.payment.filter(row => row.component !== "Total").reduce((sum, row) => sum + row.after, 0) !== total.after)) {
                details.append(element("p", null, "Recorded components do not reconcile to the recorded total. No missing amount has been inferred."));
            }
            if (diff.evidenceChanged) details.append(element("p", null, "Pricing evidence changed separately."));
            details.append(element("p", "empty-row", "Recorded amounts only; this does not establish a transfer, refund or outstanding balance."));
        }
        target.append(details);
    }
    const snapshots = projection.permittedTermsVersions ?? [];
    if (snapshots.length) {
        const details = element("details", "terms-detail");
        details.setAttribute("data-terms-key", "snapshots");
        details.open = openStates.get("snapshots") ?? false;
        details.append(element("summary", null, "Full permitted saved terms"));
        const select = element("select");
        select.setAttribute("aria-label", "Inspect saved participant terms version");
        const content = element("div");
        for (const [index, terms] of [...snapshots].reverse().entries()) {
            const option = element("option", null, terms.version == null
                ? "Unavailable saved version" : `v${terms.version}${terms.unavailableReason ? " · unavailable" : ""}`);
            option.value = terms.version == null ? `unavailable-${index}` : String(terms.version);
            select.append(option);
        }
        if ([...select.options].some(option => option.value === selectedVersion)) select.value = selectedVersion;
        const show = () => {
            const terms = [...snapshots].reverse()[select.selectedIndex];
            content.replaceChildren();
            if (!terms) return;
            if (terms.unavailableReason) {
                content.append(element("p", "empty-row", terms.unavailableReason));
                return;
            }
            for (const row of terms.outputs) content.append(element("p", null, `${row.name} × ${row.requiredQuantity} · ${row.mustBeHq ? "HQ" : "NQ accepted"}`));
            for (const row of terms.materials) content.append(element("p", null, `${row.name} × ${row.quantity} · ${row.requiresHq ? "HQ" : "NQ"} · ${row.responsibility}`));
            content.append(element("p", null, `${terms.payment.total.toLocaleString()} gil · ${terms.payment.schedule} · ${terms.payment.customTerms ?? ""}`),
                element("p", null, terms.deliveryInstructions), element("p", null, terms.contactInstructions));
        };
        select.onchange = show;
        details.append(select, content);
        target.append(details);
        show();
    }
}

const MESSAGE_MAX_LENGTH = 1000;

// The conversation between the crafter (this page's participant) and the commissioner.
// Posting follows the participant-mutation rules; outside them the thread stays readable.
function renderMessages() {
    const projection = state.projection;
    const section = byId("messages");
    const form = byId("commentForm");
    section.hidden = projection.kind !== "participant";
    if (section.hidden) {
        form.onsubmit = null;
        return;
    }
    const allowed = canUseActiveParticipantMutations(projection);
    form.hidden = !allowed;
    form.onsubmit = allowed ? submitComment : null;
    const commissioner = latestCommissionerName(projection);
    setText("messagesWith", `With ${commissioner ?? "the commissioner"}`);
    byId("commentText").placeholder = `Message ${commissioner ?? "the commissioner"}…`;

    const currentClaimRevision = latestActivityRevision(projection, "ClaimAccepted");
    const messages = projection.activity
        .filter(item => item.kind === "CommentAdded")
        .sort((left, right) => left.commissionRevision - right.commissionRevision);
    renderMessageThread(messages, allowed, currentClaimRevision);
}

function latestCommissionerName(projection) {
    return [...projection.activity]
        .filter(item => item.actorKind === "Commissioner" && item.actorDisplayName)
        .sort((left, right) => right.commissionRevision - left.commissionRevision)[0]
        ?.actorDisplayName ?? null;
}

// Appends only new messages so the log region announces just those; anything else
// (a different history, the empty state) rebuilds the thread quietly.
function renderMessageThread(messages, allowed, currentClaimRevision) {
    const thread = byId("messageThread");
    const rendered = [...thread.querySelectorAll("[data-event-id]")]
        .map(node => node.dataset.eventId);
    const extendsRendered = rendered.length > 0 &&
        rendered.length <= messages.length &&
        rendered.every((eventId, index) => messages[index].eventId === eventId);
    const nearBottom = thread.scrollHeight - thread.scrollTop - thread.clientHeight < 48;

    if (!messages.length) {
        thread.setAttribute("aria-busy", "true");
        thread.replaceChildren(element(
            "li",
            "empty-row",
            allowed ? "No messages yet. Start the conversation." : "No messages."));
        thread.removeAttribute("aria-busy");
        return;
    }
    if (!extendsRendered) {
        thread.setAttribute("aria-busy", "true");
        thread.replaceChildren();
    }
    let appendedMine = false;
    for (const message of messages.slice(extendsRendered ? rendered.length : 0)) {
        const node = createMessage(message, currentClaimRevision);
        appendedMine ||= node.classList.contains("is-mine");
        thread.append(node);
    }
    thread.removeAttribute("aria-busy");
    if (!extendsRendered || nearBottom || appendedMine) {
        thread.scrollTop = thread.scrollHeight;
    }
}

function createMessage(item, currentClaimRevision) {
    // Crafter messages from before the current claim belong to an earlier crafter.
    const mine = item.actorKind === "Crafter" && item.commissionRevision >= currentClaimRevision;
    const node = element("li", mine ? "message is-mine" : "message");
    node.dataset.eventId = item.eventId;
    const author = mine
        ? "You"
        : item.actorDisplayName ??
            (item.actorKind === "Crafter"
                ? "Earlier crafter"
                : item.actorKind === "Commissioner" ? "Commissioner" : formatWords(item.actorKind));
    const role = item.actorKind === "Crafter"
        ? "Crafter"
        : item.actorKind === "Commissioner" ? "Commissioner" : null;
    const meta = element("div", "message-meta");
    meta.append(element("strong", null, author));
    if (role && role !== author) meta.append(element("span", "message-role", role));
    const time = element("time", null, formatShortDate(item.createdAtUtc));
    time.dateTime = new Date(item.createdAtUtc).toISOString();
    meta.append(time);
    node.append(meta, element("p", "message-body", item.comment ?? ""));
    return node;
}

function updateCommentCount() {
    const length = byId("commentText").value.length;
    const count = byId("commentCount");
    count.textContent = `${length} / ${MESSAGE_MAX_LENGTH}`;
    count.hidden = length < MESSAGE_MAX_LENGTH * 0.8;
    count.classList.toggle("is-near-limit", length >= MESSAGE_MAX_LENGTH * 0.9);
}

function formatPaymentSchedule(value) {
    if (value === "OnDelivery") return "On delivery";
    return formatWords(value);
}

function formatDeliveryInstructions(value) {
    return value || "No delivery instructions were published.";
}

function formatWords(value) {
    return value.replace(/([a-z])([A-Z])/g, "$1 $2");
}

function formatCostBasis(value) {
    const words = formatWords(value || "Unspecified");
    return words.charAt(0) + words.slice(1).toLowerCase();
}

function requiredUserText(value, label) {
    const text = value.trim();
    if (!text) {
        throw new CommissionClientError(`${label} is required.`, "invalid-input");
    }
    return text;
}

function showActionForm(form) {
    const target = byId("nextStepForm");
    target.replaceChildren(form);
    target.hidden = false;
    target.scrollIntoView({ behavior: "smooth", block: "center" });
}

function addFormFooter(form, submitLabel, onCancel = closeActionForm) {
    const actions = element("div", "inline-actions");
    const submit = element("button", "button primary", submitLabel);
    submit.type = "submit";
    actions.append(
        createButton("Cancel", onCancel),
        submit
    );
    form.append(actions);
}

function closeActionForm() {
    byId("nextStepForm").replaceChildren();
    byId("nextStepForm").hidden = true;
}

function openClaimForm() {
    state.selectedLodestone = null;
    const form = element("form", "action-form");
    const grid = element("div", "form-grid");
    const character = createInput("text", "characterName", {
        maxLength: 64,
        autocomplete: "off",
        placeholder: "First Last"
    });
    const world = createInput("text", "homeWorld", {
        maxLength: 32,
        autocomplete: "off",
        placeholder: "Behemoth"
    });
    grid.append(
        createField("In-game character", character),
        createField("Home world", world)
    );

    const searchActions = element("div", "inline-actions");
    const search = createButton("Find on Lodestone", async () => {
        await searchLodestone(character.value, world.value, results, preview, error);
    }, "button primary");
    searchActions.append(search);
    const results = element("div", "lodestone-results");
    const preview = element("div");
    const error = element("p", "form-error");
    error.hidden = true;
    if (state.account) {
        const account = element("div", "lodestone-preview");
        account.append(
            element("span", null, "✓"),
            element("div", null));
        account.lastElementChild.append(
            element("strong", null, state.account.displayName),
            element("span", null, "Discord account verified by sign-in"));
        form.append(account);
    }
    // Returning crafters claim as a character the company already approved; the
    // Lodestone search stays one click away under "Another character…".
    const approved = element("div", "field");
    approved.hidden = true;
    const searchSection = element("div", "action-form");
    searchSection.append(grid, searchActions, results, preview);
    form.append(approved, searchSection, error);
    const relationship = buildClaimRelationship();
    form.append(relationship.node);
    addFormFooter(form, `Claim terms v${state.projection.public.terms.version}`);
    form.addEventListener("submit", async event => {
        event.preventDefault();
        if (!state.selectedLodestone) {
            error.textContent = "Select and verify one exact Lodestone character before claiming.";
            error.hidden = false;
            return;
        }
        try {
            await submitClaim({
                membershipIntent: relationship.readIntent()
            });
        } catch (caught) {
            showNotice("Claim unavailable", caught.message);
        }
    });
    showActionForm(form);
    void offerApprovedCharacters(approved, searchSection, error);
}

async function offerApprovedCharacters(target, search, error) {
    if (!state.account?.accessKey) return;
    let characters;
    try {
        characters = await state.client.loadApprovedCharacters(state.account.accessKey);
    } catch (caught) {
        // Without the list the claim falls back to the Lodestone search.
        console.warn("[Commission] approved_characters_unavailable:", caught?.code, caught?.message);
        return;
    }
    if (!characters.length || !target.isConnected || state.selectedLodestone) return;

    const options = element("div", "lodestone-results");
    const buttons = [];
    const select = (button, character) => {
        for (const item of buttons) {
            item.classList.toggle("is-selected", item === button);
            item.setAttribute("aria-pressed", String(item === button));
        }
        error.hidden = true;
        search.hidden = Boolean(character);
        state.selectedLodestone = character;
    };
    for (const character of characters) {
        const button = element("button", "lodestone-result");
        button.type = "button";
        button.append(
            element("strong", null, character.displayName),
            element(
                "span",
                null,
                `${character.worldName}${character.dataCenter ? ` · ${character.dataCenter}` : ""}`));
        button.addEventListener("click", () => select(button, character));
        buttons.push(button);
        options.append(button);
    }
    const another = element("button", "lodestone-result other", "Another character…");
    another.type = "button";
    another.addEventListener("click", () => select(another, null));
    buttons.push(another);
    options.append(another);
    target.replaceChildren(element("span", null, "Claim as"), options);
    target.hidden = false;
    select(buttons[0], characters[0]);
}

function buildClaimRelationship() {
    const company = state.projection.public.companyDisplayName;
    const membership = state.membership;
    const fieldset = element("fieldset", "claim-relationship");
    fieldset.append(element("legend", null, "Company relationship"));
    const none = { node: fieldset, readIntent: () => null };

    if (membership?.standing === "active") {
        fieldset.append(element("p", "relationship-line", `You're already a member of ${company}`));
        return none;
    }

    const contractor = element("p", "relationship-line");
    contractor.append(
        element("strong", null, "Claim as freelancer"),
        element("span", null, "Claiming does not grant company access."));
    fieldset.append(contractor);

    if (membership?.standing === "pending") {
        fieldset.append(element("p", "form-help", `Your ${company} membership request is pending.`));
        return none;
    }
    if (!membership?.canRequestMembership || !membership.accountProfileId) {
        return none;
    }

    const checkbox = createInput("checkbox", "requestMembership");
    const toggle = element("label", "checkbox-field");
    toggle.append(checkbox, element("span", null, `Request ${company} membership too`));
    const gate = element("p", "form-help", "Membership approval does not gate this work.");
    const note = createTextarea("membershipNote", {
        maxLength: MEMBERSHIP_REQUEST_NOTE_MAX_LENGTH,
        placeholder: "Optional note to company operators"
    });
    const noteField = createField("Membership note (optional)", note);
    gate.hidden = true;
    noteField.hidden = true;
    checkbox.addEventListener("change", () => {
        gate.hidden = !checkbox.checked;
        noteField.hidden = !checkbox.checked;
    });
    fieldset.append(toggle, gate, noteField);
    return {
        node: fieldset,
        readIntent: () => checkbox.checked
            ? {
                companyId: membership.companyId,
                accountProfileId: membership.accountProfileId,
                note: note.value.trim() || null
            }
            : null
    };
}

async function refreshMembershipStanding() {
    state.membership = null;
    const projection = state.projection;
    if (!state.account ||
        !projection ||
        projection.kind === "participant" ||
        projection.public.isClaimed ||
        !canClaim()) {
        return;
    }
    try {
        state.membership = await state.client.loadMembershipStanding(state.account.accessKey);
    } catch (caught) {
        console.warn(
            "[Commission] Company membership standing unavailable; the claim stays contractor-only.",
            caught?.code,
            caught?.message);
    }
}

async function completeClaimFollowUp() {
    state.claimReceipt = { claimed: true, membership: null };
    const intent = state.membershipStore.load();
    if (!intent) {
        renderClaimReceipt();
    } else if (state.projection?.kind !== "participant") {
        // The claim committed but the brief did not refresh; the next load
        // validates the saved request against the claim before sending it.
        renderClaimReceipt();
    } else {
        // Same binding rules as the reload and retry paths: only the account that
        // chose the option, for this claim, while it is held.
        const binding = await checkMembershipIntentBinding(intent);
        if (binding.discard) {
            console.warn(
                "[Commission] Discarded saved membership request without sending:",
                binding.check);
            state.membershipStore.discard();
            renderClaimReceipt();
        } else if (!binding.ok) {
            state.claimReceipt.membership = { state: "failed", error: binding.error, intent };
            renderClaimReceipt();
        } else {
            await sendMembershipRequest(intent);
        }
    }
    focusClaimReceipt();
}

// Runs on page load: a claim may have committed while its membership request
// never went out (tab closed, reload) or failed earlier.
async function resumeMembershipFollowUp() {
    const intent = state.membershipStore.load();
    if (!intent) return;
    if (state.projection.kind !== "participant" && state.access?.pending?.kind === "claim") {
        return; // The saved claim has not committed yet; its retry carries the intent.
    }
    const binding = await checkMembershipIntentBinding(intent);
    if (binding.discard) {
        console.warn(
            "[Commission] Discarded saved membership request without sending:",
            binding.check);
        state.membershipStore.discard();
        return;
    }
    if (intent.state === "failed" || !binding.ok) {
        state.claimReceipt = {
            claimed: false,
            membership: {
                state: "failed",
                error: binding.ok ? intent.error : binding.error,
                intent
            }
        };
        renderClaimReceipt();
        return;
    }
    await sendMembershipRequest(intent);
}

// The saved request may only be sent by the account that made it, for the claim
// it was made with, while that claim is still held.
async function checkMembershipIntentBinding(intent) {
    const projection = state.projection;
    if (projection.kind !== "participant") {
        return { ok: false, discard: true, check: "claim-not-held-by-this-browser" };
    }
    if (projection.claimantCharacter?.claimantCharacterId !== intent.claimantCharacterId) {
        return { ok: false, discard: true, check: "claim-replaced" };
    }
    if (projection.public.status === "Canceled" || projection.public.requiresManualResolution) {
        return { ok: false, discard: true, check: "claim-released" };
    }
    if (projection.claimAccountEvidence &&
        projection.claimAccountEvidence.profileId !== intent.accountProfileId) {
        return { ok: false, discard: true, check: "claim-account-mismatch" };
    }
    if (!state.account) {
        return {
            ok: false,
            discard: false,
            check: "account-unavailable",
            error: {
                code: "verified-discord-identity-required",
                message: "The Discord sign-in that made this request is no longer available in this browser."
            }
        };
    }
    let standing;
    try {
        standing = await state.client.loadMembershipStanding(state.account.accessKey);
    } catch (caught) {
        return {
            ok: false,
            discard: false,
            check: "account-unverified",
            error: {
                code: caught?.code ?? "unknown",
                message: caught?.message ?? "The signed-in account could not be verified."
            }
        };
    }
    if (standing.accountProfileId !== intent.accountProfileId) {
        return { ok: false, discard: true, check: "account-mismatch" };
    }
    return { ok: true, discard: false, check: null };
}

async function sendMembershipRequest(intent) {
    state.claimReceipt ??= { claimed: false, membership: null };
    state.claimReceipt.membership = { state: "sending", error: null };
    renderClaimReceipt();
    setBusy(true);
    try {
        if (!state.account) {
            throw new CommissionClientError(
                "Sign in with Discord again to send the membership request.",
                "verified-discord-identity-required");
        }
        const result = await state.client.requestMembership(
            intent.companyId,
            state.account.accessKey,
            intent.requestNote);
        state.membershipStore.discard();
        state.claimReceipt.membership = {
            state: result.state === "active" ? "member" : "sent",
            error: null
        };
    } catch (caught) {
        const error = {
            code: caught?.code ?? "unknown",
            message: caught?.message ?? "The membership request failed."
        };
        console.warn(
            "[Commission] Membership request failed after the claim committed.",
            error.code,
            error.message);
        if (error.code === "membership_request_closed") {
            // The company's decision stands; a retry cannot succeed.
            state.membershipStore.discard();
            state.claimReceipt.membership = { state: "closed", error };
            if (state.membership) {
                state.membership = { ...state.membership, standing: "closed", canRequestMembership: false };
            }
            return;
        }
        try {
            state.membershipStore.save(intent, intent.requestNote, "failed", error);
        } catch {
            // The in-page retry still holds the intent.
        }
        state.claimReceipt.membership = { state: "failed", error, intent };
    } finally {
        setBusy(false);
        renderClaimReceipt();
    }
}

async function retryMembershipRequest() {
    const intent = state.membershipStore.load() ?? state.claimReceipt?.membership?.intent;
    if (!intent) {
        throw new CommissionClientError(
            "No saved membership request is available.",
            "missing-membership-request");
    }
    const binding = await checkMembershipIntentBinding(intent);
    if (binding.discard) {
        console.warn(
            "[Commission] Discarded saved membership request without sending:",
            binding.check);
        state.membershipStore.discard();
        if (state.claimReceipt) state.claimReceipt.membership = null;
        renderClaimReceipt();
        return;
    }
    if (!binding.ok) {
        state.claimReceipt.membership = { state: "failed", error: binding.error, intent };
        renderClaimReceipt();
        focusClaimReceipt();
        return;
    }
    await sendMembershipRequest(intent);
    focusClaimReceipt();
}

function skipMembershipRequest() {
    state.membershipStore.discard();
    if (state.claimReceipt) state.claimReceipt.membership = null;
    renderClaimReceipt();
}

function renderClaimReceipt() {
    const container = byId("claimReceipt");
    const list = byId("claimReceiptItems");
    list.replaceChildren();
    const receipt = state.claimReceipt;
    const company = state.projection.public.companyDisplayName;
    if (receipt?.claimed) {
        list.append(createReceiptItem("is-done", "✓", "Commission claimed", "Your work is reserved now."));
    }
    const membership = receipt?.membership;
    if (membership?.state === "sending") {
        list.append(createReceiptItem("is-pending", "…", "Sending membership request", null));
    } else if (membership?.state === "sent") {
        list.append(createReceiptItem(
            "is-done",
            "✓",
            "Membership request sent",
            `${company} approves company access separately.`));
    } else if (membership?.state === "member") {
        list.append(createReceiptItem("is-done", "✓", `You're already a member of ${company}`, null));
    } else if (membership?.state === "closed") {
        const item = createReceiptItem(
            "is-failed",
            "✕",
            "Membership request not sent",
            `${membership.error.message} (${membership.error.code}) Your claim is kept.`);
        item.setAttribute("role", "alert");
        list.append(item);
    } else if (membership?.state === "failed") {
        const item = createReceiptItem(
            "is-failed",
            "✕",
            "Membership request not sent",
            `${membership.error.message} (${membership.error.code}) Your claim is kept.`);
        item.setAttribute("role", "alert");
        const actions = element("div", "inline-actions");
        if (state.account) {
            actions.append(
                createButton("Retry membership request", retryMembershipRequest, "button primary"));
        }
        actions.append(createButton("Skip membership request", skipMembershipRequest));
        item.lastElementChild.append(actions);
        list.append(item);
    }
    container.hidden = list.childElementCount === 0;
}

function createReceiptItem(tone, mark, title, body) {
    const item = element("li", `receipt-item ${tone}`);
    const marker = element("span", "receipt-mark", mark);
    marker.setAttribute("aria-hidden", "true");
    const text = element("div");
    text.append(element("strong", null, title));
    if (body) text.append(element("span", null, body));
    item.append(marker, text);
    return item;
}

function focusClaimReceipt() {
    const container = byId("claimReceipt");
    if (container.hidden) return;
    container.scrollIntoView({ behavior: "smooth", block: "center" });
    container.focus({ preventScroll: true });
}

async function searchLodestone(characterName, worldName, results, preview, error) {
    error.hidden = true;
    results.replaceChildren(element("p", "form-help", "Searching Lodestone…"));
    preview.replaceChildren();
    state.selectedLodestone = null;
    try {
        const candidates = await state.lodestone.search(characterName, worldName);
        results.replaceChildren();
        if (!candidates.length) {
            results.append(element("p", "form-help", "No matching Lodestone characters were found."));
            return;
        }
        for (const candidate of candidates) {
            const button = element("button", "lodestone-result");
            button.type = "button";
            button.append(
                element("strong", null, candidate.displayName),
                element(
                    "span",
                    null,
                    `${candidate.worldName}${candidate.dataCenter ? ` · ${candidate.dataCenter}` : ""}`)
            );
            button.addEventListener("click", async () => {
                await selectLodestoneCandidate(candidate, preview, error);
            });
            results.append(button);
        }
    } catch (caught) {
        error.textContent = caught.message;
        error.hidden = false;
        results.replaceChildren();
    }
}

async function selectLodestoneCandidate(candidate, target, error) {
    error.hidden = true;
    target.replaceChildren(element("p", "form-help", "Loading exact character details…"));
    try {
        const preview = await state.lodestone.preview(candidate.lodestoneCharacterId);
        if (preview.displayName !== candidate.displayName ||
            preview.worldName.toLowerCase() !== candidate.worldName.toLowerCase()) {
            throw new CommissionClientError(
                "The Lodestone preview no longer matches the selected search result.",
                "lodestone-candidate-changed");
        }
        state.selectedLodestone = preview;
        const card = element("div", "lodestone-preview");
        if (preview.avatarUrl) {
            const avatar = document.createElement("img");
            avatar.src = preview.avatarUrl;
            avatar.alt = "";
            avatar.referrerPolicy = "no-referrer";
            card.append(avatar);
        } else {
            card.append(element("span", null, "✓"));
        }
        const identity = element("div");
        identity.append(
            element("strong", null, `${preview.displayName} · ${preview.worldName}`),
            element(
                "span",
                null,
                `${preview.freeCompanyName ?? "No Free Company shown"} · Verified ${formatShortDate(preview.retrievedAtUtc)}`)
        );
        card.append(identity);
        target.replaceChildren(card);
    } catch (caught) {
        state.selectedLodestone = null;
        target.replaceChildren();
        error.textContent = caught.message;
        error.hidden = false;
    }
}

async function submitClaim(request) {
    if (state.projection.public.claimIdentityVersion !== 2) {
        throw new CommissionClientError(
            "The commission host is updating its claim format. Your claim has not been submitted; try again when the release finishes.",
            "claim-identity-version-mismatch");
    }
    const selected = state.selectedLodestone;
    if (!state.account) {
        throw new CommissionClientError(
            "Sign in with Discord before claiming.",
            "verified-discord-identity-required");
    }
    const payload = {
        claimIdentityVersion: 2,
        termsVersion: state.projection.public.terms.version,
        claimantCharacter: {
            claimantCharacterId: crypto.randomUUID(),
            characterName: selected.displayName,
            homeWorld: selected.worldName,
            lodestoneCharacterId: selected.lodestoneCharacterId,
            lodestoneProfileUrl: selected.lodestoneProfileUrl,
            submittedAtUtc: new Date().toISOString()
        },
        verifiedDiscordRequired: true
    };
    // Saved before the claim so a committed claim can always finish or retry its
    // membership request; the claim itself never waits on membership.
    if (request.membershipIntent) {
        state.membershipStore.save(
            {
                companyId: request.membershipIntent.companyId,
                accountProfileId: request.membershipIntent.accountProfileId,
                claimantCharacterId: payload.claimantCharacter.claimantCharacterId
            },
            request.membershipIntent.note);
    } else {
        state.membershipStore.discard();
    }
    const access = state.store.beginAuthorityExchange("claim", payload);
    state.access = access;
    await sendAuthorityExchange(
        "claim",
        access,
        state.capabilities.claimCapability,
        "Commission claimed.");
}

async function retryClaim() {
    const access = state.store.load();
    if (!access?.pending || access.pending.kind !== "claim") {
        throw new CommissionClientError("No saved claim command is available.", "missing-pending-claim");
    }
    if (!state.account) {
        // Claims are account-bound: sign in first, then the same saved claim resumes.
        await startDiscordClaimSignIn();
        return;
    }
    await sendAuthorityExchange(
        "claim",
        access,
        state.capabilities.claimCapability,
        "Commission claimed.");
}

async function recoverAccess() {
    if (!state.capabilities.recoveryGrantId) {
        throw new CommissionClientError(
            "The recovery link does not identify a one-time recovery grant.",
            "missing-recovery-grant");
    }
    const access = state.store.beginAuthorityExchange("recover", {
        recoveryGrantId: state.capabilities.recoveryGrantId
    });
    state.access = access;
    await sendAuthorityExchange(
        "redeem-participant-recovery",
        access,
        state.capabilities.recoveryCapability,
        "Participant access restored. Your private workspace link is ready; keep it private.");
}

// A claim link, or the signed-in account when opened from the Crafter hub.
function canClaim() {
    return Boolean(state.capabilities?.claimCapability || state.accountClaim);
}

async function sendAuthorityExchange(command, access, authority, successMessage) {
    const accountClaim = command === "claim" && !authority && state.accountClaim && state.account;
    if (!authority && !accountClaim) {
        showNotice(
            "Authority missing",
            "The URL fragment no longer contains the required claim or recovery capability. Ask the commissioner for a fresh link.");
        return;
    }
    setBusy(true);
    clearNotice();
    let applied = false;
    try {
        const authorization = createCommandAuthorization(
            state.projection,
            null,
            command === "claim"
                ? {
                    claimCapability: authority,
                    accountAccessKey: state.account?.accessKey ?? null
                }
                : { recoveryCapability: authority },
            access.pending.commandId);
        await state.client.command(
            command,
            {
                ...access.pending.payload,
                newParticipantCredential: access.participantSecret
            },
            authorization);
        applied = true;
        state.accountClaim = false;
        state.store.completeAuthorityExchange(access);
        replaceParticipantCapabilityFragment(access.participantSecret);
        state.capabilities = {
            claimCapability: null,
            recoveryCapability: null,
            recoveryGrantId: null,
            bootstrapToken: null,
            participantCapability: null
        };
        await reloadProjection(successMessage);
        carryMembershipIntent(access.pending, state.projection);
    } catch (caught) {
        if (!applied && command === "claim" &&
            caught?.status === 409 && caught?.code === "claim_price_changed") {
            // Not a refusal: prices were refreshed and the claim waits for the crafter
            // to accept the new payment. The exact saved claim stays as it is.
            await presentClaimPriceChange(caught, access);
            return;
        }
        const refreshableConflict = !applied &&
            caught?.status === 409 &&
            ["projection_conflict", "revision_conflict"].includes(caught?.code);
        // An account-required refusal keeps the exact saved claim for the sign-in retry.
        let refusedClaim = !applied && command === "claim" &&
            caught?.code !== "claim_requires_account" &&
            caught?.status >= 400 && caught?.status < 500 &&
            ![408, 429].includes(caught.status);
        if (refusedClaim) {
            // A refused retry does not prove the original attempt failed: its response may
            // have been lost after commit. Probe with the saved participant secret first.
            let committed = null;
            try {
                const probe = await state.client.load(access.participantSecret);
                committed = probe?.kind === "participant";
            } catch (probeError) {
                if (probeError?.status === 401) {
                    // The saved participant secret was never installed: the claim did not commit.
                    committed = false;
                } else {
                    console.warn(
                        "[Commission] claim_refusal_probe_failed: keeping saved claim for retry.",
                        probeError?.code,
                        probeError?.message);
                }
            }
            if (committed === true) {
                console.warn("[Commission] claim_refused_but_committed:", caught.code);
                state.accountClaim = false;
                state.store.completeAuthorityExchange(access);
                replaceParticipantCapabilityFragment(access.participantSecret);
                state.capabilities = {
                    claimCapability: null,
                    recoveryCapability: null,
                    recoveryGrantId: null,
                    bootstrapToken: null,
                    participantCapability: null
                };
                await reloadProjection(successMessage);
                carryMembershipIntent(access.pending, state.projection);
                return;
            }
            if (committed === false) {
                console.warn("[Commission] claim_refused:", caught.code);
                // A refused account claim (revoked, visibility off, slot taken) will keep
                // failing; stop offering it until the page reloads its standing.
                state.accountClaim = false;
                state.store.discard();
                state.membershipStore.discard();
                state.access = null;
                render();
            } else {
                refusedClaim = false;
            }
        }
        if (refreshableConflict) {
            try {
                const refreshed = await loadPortableCommissionProjection(
                    state.client,
                    state.capabilities,
                    state.access);
                state.projection = refreshed.projection;
                state.capabilities.participantCapability =
                    refreshed.participantCapability;
                render();
            } catch {
                // Preserve the original conflict and exact pending command for retry.
            }
        }
        showNotice(
            applied ? "The command was accepted but the brief did not refresh" : "The command did not complete",
            applied
                ? command === "claim"
                    ? caught.message
                    : `${caught.message} Your private workspace link is saved; you can return to it later.`
                : refusedClaim
                    ? caught.message
                    : `${caught.message} Your claim may not have gone through. Retry to finish it — you won't create a duplicate claim.`);
    } finally {
        setBusy(false);
    }
    if (applied && command === "claim") {
        await completeClaimFollowUp();
    }
}

// claim_price_changed carries previousPayment, currentPayment, changePercent and
// termsVersion; read them defensively in case they arrive nested.
function readClaimPriceChange(error) {
    const body = error?.details;
    const sources = [body, body?.details, body?.error, body?.data]
        .filter(value => value && typeof value === "object");
    const pick = name => {
        for (const source of sources) {
            const value = source[name];
            if (value != null && value !== "" && Number.isFinite(Number(value))) return Number(value);
        }
        return null;
    };
    return {
        previousPayment: pick("previousPayment"),
        currentPayment: pick("currentPayment"),
        termsVersion: pick("termsVersion")
    };
}

async function presentClaimPriceChange(error, access) {
    const change = readClaimPriceChange(error);
    console.warn(
        "[Commission] claim_price_changed:",
        change.previousPayment,
        "->",
        change.currentPayment,
        "terms",
        change.termsVersion);
    try {
        const refreshed = await loadPortableCommissionProjection(
            state.client,
            state.capabilities,
            state.access);
        state.projection = refreshed.projection;
        state.capabilities.participantCapability = refreshed.participantCapability;
    } catch (caught) {
        console.warn(
            "[Commission] claim_price_change_refresh_failed:",
            caught?.code,
            caught?.message);
    }
    state.claimPriceChange = { ...change, commandId: access.pending.commandId };
    render();
    const nextStep = byId("nextStep");
    nextStep.scrollIntoView({ behavior: "smooth", block: "center" });
    nextStep.querySelector(".button.primary")?.focus({ preventScroll: true });
}

function resolveClaimPriceChangeStep() {
    const change = state.claimPriceChange;
    const terms = state.projection.public.terms;
    // The loaded terms are authoritative once they are at least as new as the notice.
    if (change.termsVersion == null || terms.version > change.termsVersion) {
        change.termsVersion = terms.version;
        change.currentPayment = terms.payment.total;
    }
    const current = change.currentPayment ?? terms.payment.total;
    const previous = change.previousPayment;
    let body = "The payment changed. Review the terms and claim again.";
    if (previous != null && previous > 0 && current !== previous) {
        const delta = current - previous;
        const percent = Math.round(Math.abs(delta) / previous * 1000) / 10;
        body = `Material prices were refreshed. Your payment ${delta > 0 ? "went up" : "went down"} ` +
            `from ${formatGil(previous)} to ${formatGil(current)} (${delta > 0 ? "+" : "−"}${percent}%). ` +
            "You haven't claimed it yet.";
    }
    return {
        title: `Payment is now ${formatGil(current)}`,
        body,
        tone: "waiting",
        actions: [
            {
                label: `Claim at ${formatGil(current)}`,
                primary: true,
                run: claimAtChangedPayment
            },
            {
                label: "Don't claim",
                run: abandonPriceChangedClaim
            }
        ]
    };
}

// Resends the exact saved claim (same character and membership choice) naming the
// current terms. A new command identity keeps it distinct from the refused attempt.
async function claimAtChangedPayment() {
    const saved = state.store.load();
    if (saved?.pending?.kind !== "claim") {
        state.claimPriceChange = null;
        render();
        throw new CommissionClientError("No saved claim command is available.", "missing-pending-claim");
    }
    const termsVersion = state.claimPriceChange?.termsVersion ?? state.projection.public.terms.version;
    state.claimPriceChange = null;
    state.store.discard();
    const access = state.store.beginAuthorityExchange("claim", {
        ...saved.pending.payload,
        termsVersion
    });
    state.access = access;
    await sendAuthorityExchange(
        "claim",
        access,
        state.capabilities.claimCapability,
        "Commission claimed.");
}

function abandonPriceChangedClaim() {
    state.claimPriceChange = null;
    state.store.discard();
    state.membershipStore.discard();
    state.access = null;
    render();
}

function openPaymentRequestForm() {
    const form = element("form", "action-form");
    const schedule = createSelect("requestedSchedule", [
        ["Advance", "Advance"],
        ["OnDelivery", "On delivery"],
        ["Custom", "Custom timing"]
    ]);
    schedule.value = state.projection.public.terms.payment.schedule;
    const customTerms = createInput("text", "requestedCustomTerms", {
        maxLength: 500,
        placeholder: "Describe timing only; the agreed total does not change here"
    });
    const customField = createField("Requested custom timing", customTerms);
    customField.hidden = schedule.value !== "Custom";
    schedule.addEventListener("change", () => {
        customField.hidden = schedule.value !== "Custom";
        customTerms.required = schedule.value === "Custom";
    });
    const reason = createTextarea("reason", {
        required: true,
        maxLength: 1000,
        placeholder: "Why would a different payment schedule help?"
    });
    form.append(
        element(
            "p",
            "form-help",
            `The accepted total remains ${formatGil(state.projection.public.terms.payment.total)}. This request proposes timing only and does not alter authoritative pricing.`),
        createField("Requested schedule", schedule),
        customField,
        createField("Reason", reason)
    );
    addFormFooter(form, "Send request");
    form.addEventListener("submit", async event => {
        event.preventDefault();
        try {
            await runParticipantCommand(
                "request-payment-policy-change",
                {
                    requestedSchedule: paymentScheduleValue(schedule.value),
                    requestedCustomTerms: schedule.value === "Custom"
                        ? requiredUserText(customTerms.value, "Custom timing")
                        : null,
                    reason: requiredUserText(reason.value, "Reason")
                },
                "Payment schedule request sent.");
        } catch (caught) {
            showNotice("Payment request unavailable", caught.message);
        }
    });
    showActionForm(form);
}

function openPaymentReceiptForm() {
    const brief = state.projection.public;
    const form = element("form", "action-form");
    const note = createTextarea("note", {
        required: true,
        maxLength: 500,
        placeholder: "Where or how was the payment received?"
    });
    form.append(
        element(
            "p",
            "form-help",
            `Confirm ${formatGil(brief.terms.payment.total)} received for terms v${brief.terms.version}. This is your attestation, not automated in-game evidence.`),
        createField("Receipt note", note)
    );
    addFormFooter(form, "Confirm receipt");
    form.addEventListener("submit", async event => {
        event.preventDefault();
        try {
            await runParticipantCommand(
                "confirm-payment-received",
                {
                    termsVersion: brief.terms.version,
                    note: requiredUserText(note.value, "Receipt note")
                },
                "Payment receipt confirmed.");
        } catch (caught) {
            showNotice("Payment confirmation unavailable", caught.message);
        }
    });
    showActionForm(form);
}

function openPaymentRetractionForm() {
    openReasonForm(
        "Retract payment confirmation",
        "Explain what was incorrect. Work remains locked until both parties confirm the corrected exchange.",
        "Retract confirmation",
        "retract-payment",
        "Payment confirmation retracted.");
}

function openSettlementReceiptForm() {
    const brief = state.projection.public;
    const form = element("form", "action-form");
    const note = createTextarea("note", {
        required: true,
        maxLength: 500,
        placeholder: "Where or how was the final payment received?"
    });
    form.append(
        element(
            "p",
            "form-help",
            `Confirm ${formatGil(brief.terms.payment.total)} received for terms v${brief.terms.version}. This is your attestation, not automated in-game evidence.`),
        createField("Receipt note", note)
    );
    addFormFooter(form, "Confirm final payment");
    form.addEventListener("submit", async event => {
        event.preventDefault();
        try {
            await runParticipantCommand(
                "confirm-settlement-received",
                {
                    termsVersion: brief.terms.version,
                    note: requiredUserText(note.value, "Receipt note")
                },
                "Final payment receipt confirmed.");
        } catch (caught) {
            showNotice("Settlement confirmation unavailable", caught.message);
        }
    });
    showActionForm(form);
}

function openSettlementRetractionForm() {
    openReasonForm(
        "Retract final-payment confirmation",
        "Explain what was incorrect. The commission returns to settlement pending until both parties confirm the corrected exchange.",
        "Retract confirmation",
        "retract-settlement",
        "Final-payment confirmation retracted.");
}

function paymentScheduleValue(schedule) {
    return { Advance: 0, OnDelivery: 1, Custom: 2 }[schedule];
}

function openReleaseForm() {
    const directRelease = canReleaseBeforeWork(state.projection);
    openReasonForm(
        directRelease ? "Release commission" : "Withdraw from commission",
        directRelease
            ? "Explain why you are releasing the claim. The slot will reopen and this event remains in commission history."
            : "Explain why you are withdrawing. Because payment, materials, clearance, or work already began, the commission will leave public channels and require company resolution.",
        directRelease ? "Release claim" : "Require company resolution",
        "release-claim",
        directRelease ? "Claim released." : "Withdrawal recorded for company resolution.");
}

function openDeliveryHandoffForm() {
    const form = element("form", "action-form");
    const method = element("select");
    for (const [value, label] of [
        ["Mail", "Mail"],
        ["CompanyRepresentative", "Company representative"],
        ["Other", "Other"]
    ]) {
        const option = element("option", null, label);
        option.value = value;
        method.append(option);
    }
    const recipient = createInput("text", "handoff-recipient", {
        maxLength: 200,
        placeholder: "Recipient or representative (optional)"
    });
    const note = createTextarea("handoff-note", {
        maxLength: 1000,
        placeholder: "Delivery note (required for Other)"
    });
    form.append(
        element("strong", null, "Sent for review"),
        element("p", "form-help", "Record where the completed project went. This gives the commissioner review context; it does not accept delivery."),
        createField("Method", method),
        createField("Recipient", recipient),
        createField("Note", note));
    addFormFooter(form, "Record handoff");
    form.addEventListener("submit", async event => {
        event.preventDefault();
        const normalizedNote = note.value.trim();
        if (method.value === "Other" && !normalizedNote) {
            showNotice("Delivery note required", "Describe the other delivery method before recording the handoff.");
            return;
        }
        await runParticipantCommand(
            "record-delivery-handoff",
            {
                method: method.value,
                recipient: recipient.value.trim() || null,
                note: normalizedNote || null
            },
            "Delivery handoff recorded for commissioner review.");
    });
    showActionForm(form);
}

function openReasonForm(title, help, submitLabel, command, successMessage) {
    const form = element("form", "action-form");
    const reason = createTextarea("reason", {
        required: true,
        maxLength: 1000,
        placeholder: help
    });
    form.append(element("strong", null, title), element("p", "form-help", help), createField("Reason", reason));
    addFormFooter(form, submitLabel);
    form.addEventListener("submit", async event => {
        event.preventDefault();
        try {
            await runParticipantCommand(
                command,
                { reason: requiredUserText(reason.value, "Reason") },
                successMessage);
        } catch (caught) {
            showNotice("Action unavailable", caught.message);
        }
    });
    showActionForm(form);
}

async function acknowledgeTerms() {
    await runParticipantCommand(
        "acknowledge-terms",
        { termsVersion: state.projection.public.terms.version },
        `Terms v${state.projection.public.terms.version} accepted.`);
}

async function acknowledgeMaterials() {
    const quantities = state.projection.public.terms.materials
        .filter(item => item.responsibility === "Provided")
        .map(item => ({
            lineId: item.lineId,
            itemId: item.itemId,
            quantity: item.quantity
        }));
    if (!quantities.length) {
        showNotice(
            "No promised bundle",
            "The accepted terms contain no company-provided material quantities.");
        return;
    }
    await runParticipantCommand(
        "acknowledge-company-materials",
        { quantities },
        "Complete company material bundle acknowledged.");
}

async function submitProgress(event) {
    event.preventDefault();
    const brief = state.projection.public;
    const outputs = [];
    for (const output of brief.terms.outputs) {
        const completed = Number(document.querySelector(`[name="completed-${output.lineId}"]`)?.value);
        if (!Number.isSafeInteger(completed) ||
            completed < 0 ||
            completed > output.requiredQuantity) {
            showNotice(
                "Progress is invalid",
                `${output.name}: completed must be between 0 and ${output.requiredQuantity}.`);
            return;
        }
        outputs.push({
            lineId: output.lineId,
            itemId: output.itemId,
            completedQuantity: completed,
            readyQuantity: completed
        });
    }
    await runParticipantCommand(
        "report-progress",
        { outputs, comment: null },
        "Item-level progress saved.");
}

async function submitComment(event) {
    event.preventDefault();
    const input = byId("commentText");
    const comment = input.value.trim();
    if (!comment) {
        input.focus();
        return;
    }
    // The draft is kept unless the message was actually recorded.
    if (await runParticipantCommand("add-comment", { comment }, "Message sent.")) {
        input.value = "";
        updateCommentCount();
    }
    input.focus();
}

function handleCommentKeydown(event) {
    if (event.key !== "Enter" || !(event.ctrlKey || event.metaKey)) return;
    event.preventDefault();
    const form = byId("commentForm");
    if (!form.hidden && !state.busy) form.requestSubmit();
}

// Returns true once the host recorded the command, even if the refresh afterwards failed.
async function runParticipantCommand(command, payload, successMessage) {
    const allowed = SETTLEMENT_COMMANDS.has(command)
        ? canUseSettlementCommands(state.projection)
        : canUseActiveParticipantMutations(state.projection);
    if (!allowed || !state.access?.participantSecret) {
        showNotice(
            "Participant action unavailable",
            "This browser lacks active participant authority, or the commission is no longer open to ordinary participant changes.");
        return false;
    }
    if (command === "report-progress" &&
        requiresTermsAcknowledgement(state.projection)) {
        showNotice(
            "Accept the current terms first",
            "Review and accept the revised terms before continuing work on this commission.");
        return false;
    }
    setBusy(true);
    clearNotice();
    let applied = false;
    try {
        await state.client.command(
            command,
            payload,
            createCommandAuthorization(state.projection, state.access));
        applied = true;
        closeActionForm();
        await reloadProjection(successMessage);
    } catch (caught) {
        showNotice(
            applied ? "The commission changed but the brief did not refresh" : "The commission was not changed",
            caught.message);
    } finally {
        setBusy(false);
    }
    return applied;
}

byId("progressForm").addEventListener("submit", submitProgress);
byId("commentText").addEventListener("keydown", handleCommentKeydown);
byId("commentText").addEventListener("input", updateCommentCount);
updateCommentCount();
window.addEventListener("pagehide", () => state.projectionStream?.stop(), { once: true });
load().catch(showFatal);
