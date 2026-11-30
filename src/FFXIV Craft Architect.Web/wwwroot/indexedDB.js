// IndexedDB module for FFXIV Craft Architect Web
// Uses Unix timestamps (seconds since epoch) for serialization safety
// Database separation expresses authority and lifecycle only. Same-origin scripts
// can access every database, and IndexedDB does not synchronize branches or origins.

const LEGACY_DB_NAME = 'FFXIVCraftArchitect';
const LEGACY_DB_VERSION = 15;
const PERSONAL_DB_NAME = 'FFXIVCraftArchitect.Personal';
const PERSONAL_DB_VERSION = 1;
const MARKET_DB_NAME = 'FFXIVCraftArchitect.Market';
const MARKET_DB_VERSION = 1;
const COMPANY_DB_NAME = 'FFXIVCraftArchitect.Company';
const COMPANY_DB_VERSION = 4;
const ENGINE_DB_NAME = 'FFXIVCraftArchitect.Engine';
const ENGINE_DB_VERSION = 1;
const DB_NAME = LEGACY_DB_NAME;
// Retained as the public compatibility value while callers move to schemaVersions.
const DB_VERSION = LEGACY_DB_VERSION;
const MODULE_REVISION = 33;
const APPROXIMATE_MARKET_ENTRY_BYTES = 256 * 1024;
const STORE_STORAGE_METADATA = 'storageMetadata';
const STORE_PLANS = 'plans';
const STORE_PLAN_COMPONENTS = 'planComponents';
const STORE_PLAN_SUMMARIES = 'planSummaries';
const STORE_SETTINGS = 'settings';
const STORE_MARKET_CACHE = 'marketCache';
const STORE_TRADE_COMPANY_PROFILES = 'tradeCompanyProfiles';
const STORE_TRADE_CRAFTERS = 'tradeCrafters';
const STORE_TRADE_ORDERS = 'tradeOrders';
const STORE_HOSTED_OWNER_STATE = 'hostedOwnerState';
const STORE_TRADE_ORDER_ARCHIVE_SUMMARIES = 'tradeOrderArchiveSummaries';
const STORE_TRADE_ORDER_CRAFT_SNAPSHOTS = 'tradeOrderCraftSnapshots';
const STORE_TRADE_PAYROLL_DRAFTS = 'tradePayrollDrafts';
const STORE_ENGINE_SESSION_MANIFESTS = 'engineSessionManifests';
const STORE_ENGINE_SESSION_REVISIONS = 'engineSessionRevisions';
const STORE_ENGINE_SESSION_COMPONENTS = 'engineSessionComponents';
const LEGACY_MIGRATION_ID = 'legacy-monolith-v15';
const STORED_PLAN_SCHEMA_VERSION = 2;
// Version 2 summaries carry order classification and the leading item names so
// the plan browser never has to materialize full plans. Older summaries are
// rebuilt once from plan metadata records (component payloads are not read).
const PLAN_SUMMARY_VERSION = 2;
const PLAN_SUMMARY_TOP_ITEM_COUNT = 3;
const STORED_PLAN_COMPONENT_FIELDS = Object.freeze([
    'planJson',
    'planStateJson',
    'marketPlansJson',
    'marketIntelligenceJson',
    'marketItemAnalysesJson',
    'marketAnalysisRecipeBasisJson',
    'marketAnalysisScopeSnapshotJson',
    'procurementRouteJson'
]);

let db = null;
let personalDb = null;
let marketDb = null;
let companyDb = null;
let personalInitialization = null;
let marketInitialization = null;
let companyInitialization = null;

function attachDatabaseConnection(database, openMessage) {
    db = database;
    db.onversionchange = () => {
        console.warn('[IndexedDB] Database version changed; closing stale connection.');
        db?.close();
        db = null;
    };
    console.log(openMessage);
    return db;
}

function openExistingDatabaseVersion() {
    return new Promise((resolve, reject) => {
        const request = indexedDB.open(DB_NAME);

        request.onerror = () => reject(request.error);
        request.onsuccess = () => {
            const database = attachDatabaseConnection(
                request.result,
                `[IndexedDB] Database opened successfully (existing v${request.result.version}; app requested v${DB_VERSION})`);
            resolve(database);
        };
    });
}

/**
 * Initialize the IndexedDB database
 */
async function initLegacyDB() {
    if (db) return db;
    
    return new Promise((resolve, reject) => {
        let blocked = false;
        const request = indexedDB.open(DB_NAME, LEGACY_DB_VERSION);
        
        request.onerror = () => {
            if (request.error?.name === 'VersionError') {
                reject(new Error(
                    `[IndexedDB] ${LEGACY_DB_NAME} uses a newer incompatible schema than the migration reader ` +
                    `(maximum supported v${LEGACY_DB_VERSION}).`));
                return;
            }

            reject(request.error);
        };
        request.onblocked = () => {
            blocked = true;
            const message = '[IndexedDB] Database upgrade blocked by another open tab. Close other FFXIV Craft Architect tabs and reload.';
            console.warn(message);
            reject(new Error(message));
        };
        request.onsuccess = () => {
            if (blocked) {
                request.result.close();
                return;
            }
            const database = attachDatabaseConnection(
                request.result,
                `[IndexedDB] Database opened successfully (schema v${request.result.version}; module r${MODULE_REVISION})`);
            if (!hasRequiredLegacyStores(database)) {
                db = null;
                database.close();
                reject(new Error(
                    `[IndexedDB] ${LEGACY_DB_NAME} v${database.version} is missing required migration stores. ` +
                    'The legacy database is incompatible and was left unchanged.'));
                return;
            }
            resolve(database);
        };
        
        request.onupgradeneeded = (event) => {
            const database = event.target.result;
            const oldVersion = event.oldVersion || 0;
            
            // Plans store
            if (!database.objectStoreNames.contains(STORE_PLANS)) {
                const planStore = database.createObjectStore(STORE_PLANS, { keyPath: 'id' });
                planStore.createIndex('name', 'name', { unique: false });
                planStore.createIndex('modifiedAt', 'modifiedAt', { unique: false });
            }

            if (!database.objectStoreNames.contains(STORE_PLAN_COMPONENTS)) {
                const componentStore = database.createObjectStore(
                    STORE_PLAN_COMPONENTS,
                    { keyPath: 'id' });
                componentStore.createIndex('planId', 'planId', { unique: false });
            }

            if (!database.objectStoreNames.contains(STORE_PLAN_SUMMARIES)) {
                const summaryStore = database.createObjectStore(STORE_PLAN_SUMMARIES, { keyPath: 'id' });
                summaryStore.createIndex('name', 'name', { unique: false });
                summaryStore.createIndex('modifiedAt', 'modifiedAt', { unique: false });
                summaryStore.createIndex('savedAt', 'savedAt', { unique: false });
            }
            
            // Settings store
            if (!database.objectStoreNames.contains(STORE_SETTINGS)) {
                database.createObjectStore(STORE_SETTINGS, { keyPath: 'key' });
            }
            
            // Market cache store - migrate to Unix timestamps (v3)
            if (oldVersion < 3 && database.objectStoreNames.contains(STORE_MARKET_CACHE)) {
                database.deleteObjectStore(STORE_MARKET_CACHE);
                console.log('[IndexedDB] Deleted old market cache store for migration');
            }

            if (!database.objectStoreNames.contains(STORE_MARKET_CACHE)) {
                const cacheStore = database.createObjectStore(STORE_MARKET_CACHE, { keyPath: 'key' });
                cacheStore.createIndex('fetchedAtUnix', 'fetchedAtUnix', { unique: false });
                console.log('[IndexedDB] Created market cache store with Unix timestamp index');
            } else {
                const cacheStore = event.target.transaction.objectStore(STORE_MARKET_CACHE);
                if (!cacheStore.indexNames.contains('fetchedAtUnix')) {
                    cacheStore.createIndex('fetchedAtUnix', 'fetchedAtUnix', { unique: false });
                    console.log('[IndexedDB] Repaired missing market cache timestamp index');
                }
            }

            if (!database.objectStoreNames.contains(STORE_TRADE_COMPANY_PROFILES)) {
                const profileStore = database.createObjectStore(STORE_TRADE_COMPANY_PROFILES, { keyPath: 'id' });
                profileStore.createIndex('updatedAtUtc', 'updatedAtUtc', { unique: false });
                console.log('[IndexedDB] Created Trade company profile store');
            }

            if (!database.objectStoreNames.contains(STORE_TRADE_CRAFTERS)) {
                const crafterStore = database.createObjectStore(STORE_TRADE_CRAFTERS, { keyPath: 'id' });
                crafterStore.createIndex('companyProfileId', 'companyProfileId', { unique: false });
                crafterStore.createIndex('displayName', 'displayName', { unique: false });
                console.log('[IndexedDB] Created Trade crafter store');
            }

            if (!database.objectStoreNames.contains(STORE_TRADE_ORDERS)) {
                const orderStore = database.createObjectStore(STORE_TRADE_ORDERS, { keyPath: 'id' });
                orderStore.createIndex('companyProfileId', 'companyProfileId', { unique: false });
                orderStore.createIndex('status', 'status', { unique: false });
                orderStore.createIndex('commissionedAtUtc', 'commissionedAtUtc', { unique: false });
                console.log('[IndexedDB] Created Trade order store');
            }

            if (!database.objectStoreNames.contains(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS)) {
                const snapshotStore = database.createObjectStore(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS, { keyPath: 'id' });
                snapshotStore.createIndex('companyProfileId', 'companyProfileId', { unique: false });
                snapshotStore.createIndex('orderId', 'orderId', { unique: false });
                snapshotStore.createIndex('updatedAtUtc', 'updatedAtUtc', { unique: false });
                console.log('[IndexedDB] Created Trade order craft snapshot store');
            }

            if (!database.objectStoreNames.contains(STORE_TRADE_PAYROLL_DRAFTS)) {
                const payrollStore = database.createObjectStore(STORE_TRADE_PAYROLL_DRAFTS, { keyPath: 'id' });
                payrollStore.createIndex('companyProfileId', 'companyProfileId', { unique: false });
                payrollStore.createIndex('orderId', 'orderId', { unique: false });
                payrollStore.createIndex('planSessionVersion', 'planSessionVersion', { unique: false });
                payrollStore.createIndex('updatedAtUtc', 'updatedAtUtc', { unique: false });
                console.log('[IndexedDB] Created Trade payroll draft store');
            }

            if (!database.objectStoreNames.contains(STORE_ENGINE_SESSION_MANIFESTS)) {
                database.createObjectStore(STORE_ENGINE_SESSION_MANIFESTS, { keyPath: 'id' });
                console.log('[IndexedDB] Created Worker session manifest store');
            }

            if (!database.objectStoreNames.contains(STORE_ENGINE_SESSION_REVISIONS)) {
                const revisionStore = database.createObjectStore(
                    STORE_ENGINE_SESSION_REVISIONS,
                    { keyPath: 'id' });
                revisionStore.createIndex('createdAtUnixMilliseconds', 'createdAtUnixMilliseconds', { unique: false });
                console.log('[IndexedDB] Created Worker session revision store');
            }

            if (!database.objectStoreNames.contains(STORE_ENGINE_SESSION_COMPONENTS)) {
                const componentStore = database.createObjectStore(
                    STORE_ENGINE_SESSION_COMPONENTS,
                    { keyPath: 'id' });
                componentStore.createIndex('createdAtUnixMilliseconds', 'createdAtUnixMilliseconds', { unique: false });
                console.log('[IndexedDB] Created Worker session component store');
            }

        };
    });
}

const LEGACY_SNAPSHOT_STORES = Object.freeze([
    STORE_PLANS,
    STORE_PLAN_COMPONENTS,
    STORE_PLAN_SUMMARIES,
    STORE_SETTINGS,
    STORE_MARKET_CACHE,
    STORE_TRADE_COMPANY_PROFILES,
    STORE_TRADE_CRAFTERS,
    STORE_TRADE_ORDERS,
    STORE_TRADE_ORDER_CRAFT_SNAPSHOTS,
    STORE_TRADE_PAYROLL_DRAFTS
]);

let legacySnapshotInitialization = null;
let legacySnapshotSourceVersion = null;

async function databaseExists(name) {
    if (typeof indexedDB.databases !== 'function') {
        throw new Error(
            '[IndexedDB] This browser cannot enumerate databases, so the legacy migration cannot run safely.');
    }

    const databases = await indexedDB.databases();
    return databases.some(database => database.name === name);
}

function openSpecializedDatabase(name, version, upgrade) {
    return new Promise((resolve, reject) => {
        let blocked = false;
        const request = indexedDB.open(name, version);
        request.onerror = () => {
            if (request.error?.name === 'VersionError') {
                reject(new Error(
                    `[IndexedDB] ${name} uses a newer incompatible schema than this build supports (expected v${version}).`));
                return;
            }
            reject(request.error);
        };
        request.onblocked = () => {
            blocked = true;
            reject(new Error(
                `[IndexedDB] ${name} upgrade is blocked by another Craft Architect tab. ` +
                'The stale tab must release this database before migration can continue.'));
        };
        request.onupgradeneeded = event => upgrade(
            event.target.result,
            event.target.transaction,
            event.oldVersion || 0);
        request.onsuccess = () => {
            const database = request.result;
            if (blocked) {
                database.close();
                return;
            }
            if (database.version !== version) {
                database.close();
                reject(new Error(
                    `[IndexedDB] ${name} opened at incompatible schema v${database.version}; expected v${version}.`));
                return;
            }
            const incompatibility = specializedSchemaIncompatibility(database);
            if (incompatibility) {
                database.close();
                reject(new Error(
                    `[IndexedDB] ${name} v${version} has an incompatible schema: ${incompatibility}.`));
                return;
            }
            database.onversionchange = () => database.close();
            resolve(database);
        };
    });
}

function specializedSchemaIncompatibility(database) {
    const requiredStores = {
        [PERSONAL_DB_NAME]: [
            STORE_STORAGE_METADATA,
            STORE_PLANS,
            STORE_PLAN_COMPONENTS,
            STORE_PLAN_SUMMARIES,
            STORE_SETTINGS
        ],
        [MARKET_DB_NAME]: [STORE_STORAGE_METADATA, STORE_MARKET_CACHE],
        [COMPANY_DB_NAME]: [
            STORE_STORAGE_METADATA,
            STORE_TRADE_COMPANY_PROFILES,
            STORE_TRADE_CRAFTERS,
            STORE_TRADE_ORDERS,
            STORE_HOSTED_OWNER_STATE,
            STORE_TRADE_ORDER_ARCHIVE_SUMMARIES,
            STORE_TRADE_ORDER_CRAFT_SNAPSHOTS,
            STORE_TRADE_PAYROLL_DRAFTS
        ]
    }[database.name] ?? [];
    const missingStores = requiredStores.filter(
        storeName => !database.objectStoreNames.contains(storeName));
    if (missingStores.length > 0) {
        return `missing stores ${missingStores.join(', ')}`;
    }

    const requiredIndexes = {
        [PERSONAL_DB_NAME]: {
            [STORE_PLANS]: ['name', 'modifiedAt'],
            [STORE_PLAN_COMPONENTS]: ['planId'],
            [STORE_PLAN_SUMMARIES]: ['name', 'modifiedAt', 'savedAt']
        },
        [MARKET_DB_NAME]: {
            [STORE_MARKET_CACHE]: ['fetchedAtUnix']
        },
        [COMPANY_DB_NAME]: {
            [STORE_TRADE_COMPANY_PROFILES]: ['updatedAtUtc'],
            [STORE_TRADE_CRAFTERS]: ['companyProfileId', 'displayName'],
            [STORE_TRADE_ORDERS]: ['companyProfileId', 'status', 'commissionedAtUtc'],
            [STORE_TRADE_ORDER_CRAFT_SNAPSHOTS]: [
                'companyProfileId',
                'orderId',
                'updatedAtUtc'
            ],
            [STORE_TRADE_PAYROLL_DRAFTS]: [
                'companyProfileId',
                'orderId',
                'planSessionVersion',
                'updatedAtUtc'
            ]
        }
    }[database.name] ?? {};
    const transactionStores = Object.keys(requiredIndexes);
    if (transactionStores.length === 0) {
        return null;
    }
    const transaction = database.transaction(transactionStores, 'readonly');
    const missingIndexes = [];
    for (const [storeName, indexNames] of Object.entries(requiredIndexes)) {
        const store = transaction.objectStore(storeName);
        for (const indexName of indexNames) {
            if (!store.indexNames.contains(indexName)) {
                missingIndexes.push(`${storeName}.${indexName}`);
            }
        }
    }
    return missingIndexes.length > 0
        ? `missing indexes ${missingIndexes.join(', ')}`
        : null;
}

function createMetadataStore(database) {
    if (!database.objectStoreNames.contains(STORE_STORAGE_METADATA)) {
        database.createObjectStore(STORE_STORAGE_METADATA, { keyPath: 'id' });
    }
}

function createPersonalSchema(database) {
    createMetadataStore(database);
    if (!database.objectStoreNames.contains(STORE_PLANS)) {
        const store = database.createObjectStore(STORE_PLANS, { keyPath: 'id' });
        store.createIndex('name', 'name', { unique: false });
        store.createIndex('modifiedAt', 'modifiedAt', { unique: false });
    }
    if (!database.objectStoreNames.contains(STORE_PLAN_COMPONENTS)) {
        const store = database.createObjectStore(STORE_PLAN_COMPONENTS, { keyPath: 'id' });
        store.createIndex('planId', 'planId', { unique: false });
    }
    if (!database.objectStoreNames.contains(STORE_PLAN_SUMMARIES)) {
        const store = database.createObjectStore(STORE_PLAN_SUMMARIES, { keyPath: 'id' });
        store.createIndex('name', 'name', { unique: false });
        store.createIndex('modifiedAt', 'modifiedAt', { unique: false });
        store.createIndex('savedAt', 'savedAt', { unique: false });
    }
    if (!database.objectStoreNames.contains(STORE_SETTINGS)) {
        database.createObjectStore(STORE_SETTINGS, { keyPath: 'key' });
    }
}

function createMarketSchema(database) {
    createMetadataStore(database);
    if (!database.objectStoreNames.contains(STORE_MARKET_CACHE)) {
        const store = database.createObjectStore(STORE_MARKET_CACHE, { keyPath: 'key' });
        store.createIndex('fetchedAtUnix', 'fetchedAtUnix', { unique: false });
    }
}

function createLegacyTradeStores(database) {
    if (!database.objectStoreNames.contains(STORE_TRADE_COMPANY_PROFILES)) {
        const store = database.createObjectStore(STORE_TRADE_COMPANY_PROFILES, { keyPath: 'id' });
        store.createIndex('updatedAtUtc', 'updatedAtUtc', { unique: false });
    }
    if (!database.objectStoreNames.contains(STORE_TRADE_CRAFTERS)) {
        const store = database.createObjectStore(STORE_TRADE_CRAFTERS, { keyPath: 'id' });
        store.createIndex('companyProfileId', 'companyProfileId', { unique: false });
        store.createIndex('displayName', 'displayName', { unique: false });
    }
    if (!database.objectStoreNames.contains(STORE_TRADE_ORDERS)) {
        const store = database.createObjectStore(STORE_TRADE_ORDERS, { keyPath: 'id' });
        store.createIndex('companyProfileId', 'companyProfileId', { unique: false });
        store.createIndex('status', 'status', { unique: false });
        store.createIndex('commissionedAtUtc', 'commissionedAtUtc', { unique: false });
    }
    if (!database.objectStoreNames.contains(STORE_HOSTED_OWNER_STATE)) {
        database.createObjectStore(STORE_HOSTED_OWNER_STATE, { keyPath: 'key' });
    }
    if (!database.objectStoreNames.contains(STORE_TRADE_ORDER_ARCHIVE_SUMMARIES)) {
        database.createObjectStore(STORE_TRADE_ORDER_ARCHIVE_SUMMARIES, { keyPath: 'id' });
    }
    if (!database.objectStoreNames.contains(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS)) {
        const store = database.createObjectStore(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS, { keyPath: 'id' });
        store.createIndex('companyProfileId', 'companyProfileId', { unique: false });
        store.createIndex('orderId', 'orderId', { unique: false });
        store.createIndex('updatedAtUtc', 'updatedAtUtc', { unique: false });
    }
    if (!database.objectStoreNames.contains(STORE_TRADE_PAYROLL_DRAFTS)) {
        const store = database.createObjectStore(STORE_TRADE_PAYROLL_DRAFTS, { keyPath: 'id' });
        store.createIndex('companyProfileId', 'companyProfileId', { unique: false });
        store.createIndex('orderId', 'orderId', { unique: false });
        store.createIndex('planSessionVersion', 'planSessionVersion', { unique: false });
        store.createIndex('updatedAtUtc', 'updatedAtUtc', { unique: false });
    }
}

function createCompanySchema(database, transaction, oldVersion) {
    createMetadataStore(database);
    createLegacyTradeStores(database);
    if (oldVersion === 2) {
        const source = transaction.objectStore(STORE_TRADE_ORDER_ARCHIVE_SUMMARIES);
        const request = source.getAll();
        request.onsuccess = () => {
            const records = request.result || [];
            database.deleteObjectStore(STORE_TRADE_ORDER_ARCHIVE_SUMMARIES);
            const destination = database.createObjectStore(
                STORE_TRADE_ORDER_ARCHIVE_SUMMARIES,
                { keyPath: 'id' });
            for (const record of records) {
                if (record.connectionScopeId && record.orderId) {
                    destination.put({
                        ...record,
                        id: `${record.connectionScopeId}\u001f${String(record.orderId).toLowerCase()}`
                    });
                }
            }
        };
        request.onerror = () => transaction.abort();
    }
}

async function loadLegacySnapshot() {
    if (legacySnapshotInitialization) {
        return await legacySnapshotInitialization;
    }

    legacySnapshotInitialization = (async () => {
        if (!await databaseExists(LEGACY_DB_NAME)) {
            return Object.fromEntries(LEGACY_SNAPSHOT_STORES.map(name => [name, []]));
        }

        const legacy = await initLegacyDB();
        legacySnapshotSourceVersion = legacy.version;
        const availableStores = LEGACY_SNAPSHOT_STORES.filter(
            name => legacy.objectStoreNames.contains(name));
        const snapshot = Object.fromEntries(LEGACY_SNAPSHOT_STORES.map(name => [name, []]));
        if (availableStores.length === 0) {
            legacy.close();
            db = null;
            return snapshot;
        }

        try {
            await new Promise((resolve, reject) => {
                const transaction = legacy.transaction(availableStores, 'readonly');
                for (const storeName of availableStores) {
                    const request = transaction.objectStore(storeName).getAll();
                    request.onsuccess = () => {
                        snapshot[storeName] = request.result || [];
                    };
                    request.onerror = () => transaction.abort();
                }
                transaction.oncomplete = resolve;
                transaction.onerror = () => reject(transaction.error);
                transaction.onabort = () => reject(
                    transaction.error ?? new Error('[IndexedDB] Legacy migration snapshot aborted.'));
            });
        } finally {
            legacy.close();
            db = null;
        }
        return snapshot;
    })();

    try {
        return await legacySnapshotInitialization;
    } catch (error) {
        legacySnapshotInitialization = null;
        legacySnapshotSourceVersion = null;
        throw error;
    }
}

async function loadMigrationMarker(database) {
    return await new Promise((resolve, reject) => {
        const request = database
            .transaction(STORE_STORAGE_METADATA, 'readonly')
            .objectStore(STORE_STORAGE_METADATA)
            .get(LEGACY_MIGRATION_ID);
        request.onsuccess = () => resolve(request.result ?? null);
        request.onerror = () => reject(request.error);
    });
}

function putMigrationMarker(transaction, domain, counts) {
    transaction.objectStore(STORE_STORAGE_METADATA).put({
        id: LEGACY_MIGRATION_ID,
        schemaVersion: 1,
        domain,
        sourceDatabase: legacySnapshotSourceVersion === null ? null : LEGACY_DB_NAME,
        sourceSchemaVersion: legacySnapshotSourceVersion,
        state: 'complete',
        counts,
        completedAtUtc: new Date().toISOString()
    });
}

async function commitLegacyMigrationOnce(
    database,
    stores,
    domain,
    counts,
    writeSnapshot,
    abortedMessage) {
    await new Promise((resolve, reject) => {
        const transaction = database.transaction(stores, 'readwrite');
        let setupError = null;
        const markerRequest = transaction
            .objectStore(STORE_STORAGE_METADATA)
            .get(LEGACY_MIGRATION_ID);
        markerRequest.onsuccess = () => {
            if (markerRequest.result) {
                return;
            }

            try {
                writeSnapshot(transaction);
                putMigrationMarker(transaction, domain, counts);
            } catch (error) {
                setupError = error;
                transaction.abort();
            }
        };
        markerRequest.onerror = () => {
            setupError = markerRequest.error;
            transaction.abort();
        };
        transaction.oncomplete = resolve;
        transaction.onerror = () => reject(
            setupError ?? transaction.error);
        transaction.onabort = () => reject(
            setupError ?? transaction.error ?? new Error(abortedMessage));
    });
}

async function migratePersonalDatabase(database) {
    if (await loadMigrationMarker(database)) {
        return;
    }

    const snapshot = await loadLegacySnapshot();
    const plans = snapshot[STORE_PLANS];
    const components = snapshot[STORE_PLAN_COMPONENTS];
    const summaries = snapshot[STORE_PLAN_SUMMARIES].length > 0
        ? snapshot[STORE_PLAN_SUMMARIES]
        : plans.map(toPlanSummary);
    const settings = snapshot[STORE_SETTINGS];
    const stores = [
        STORE_STORAGE_METADATA,
        STORE_PLANS,
        STORE_PLAN_COMPONENTS,
        STORE_PLAN_SUMMARIES,
        STORE_SETTINGS
    ];

    await commitLegacyMigrationOnce(
        database,
        stores,
        'personal',
        {
            plans: plans.length,
            planComponents: components.length,
            planSummaries: summaries.length,
            settings: settings.length
        },
        transaction => {
            for (const record of plans) transaction.objectStore(STORE_PLANS).put(record);
            for (const record of components) transaction.objectStore(STORE_PLAN_COMPONENTS).put(record);
            for (const record of summaries) transaction.objectStore(STORE_PLAN_SUMMARIES).put(record);
            for (const record of settings) transaction.objectStore(STORE_SETTINGS).put(record);
        },
        '[IndexedDB] Personal storage migration aborted.');
}

async function migrateMarketDatabase(database) {
    if (await loadMigrationMarker(database)) {
        return;
    }

    const snapshot = await loadLegacySnapshot();
    const entries = snapshot[STORE_MARKET_CACHE].map(entry => {
        const fetchedAtUnix = getFetchedAtUnix(entry);
        return fetchedAtUnix > 0 ? { ...entry, fetchedAtUnix } : entry;
    });
    await commitLegacyMigrationOnce(
        database,
        [STORE_STORAGE_METADATA, STORE_MARKET_CACHE],
        'market',
        { marketCache: entries.length },
        transaction => {
            for (const record of entries) {
                transaction.objectStore(STORE_MARKET_CACHE).put(record);
            }
        },
        '[IndexedDB] Market storage migration aborted.');
}

async function migrateCompanyDatabase(database) {
    if (await loadMigrationMarker(database)) {
        return;
    }

    const snapshot = await loadLegacySnapshot();
    const stores = [
        STORE_STORAGE_METADATA,
        STORE_TRADE_COMPANY_PROFILES,
        STORE_TRADE_CRAFTERS,
        STORE_TRADE_ORDERS,
        STORE_TRADE_ORDER_CRAFT_SNAPSHOTS,
        STORE_TRADE_PAYROLL_DRAFTS
    ];
    await commitLegacyMigrationOnce(
        database,
        stores,
        'company',
        {
            tradeCompanyProfiles: snapshot[STORE_TRADE_COMPANY_PROFILES].length,
            tradeCrafters: snapshot[STORE_TRADE_CRAFTERS].length,
            tradeOrders: snapshot[STORE_TRADE_ORDERS].length,
            tradeOrderCraftSnapshots: snapshot[STORE_TRADE_ORDER_CRAFT_SNAPSHOTS].length,
            tradePayrollDrafts: snapshot[STORE_TRADE_PAYROLL_DRAFTS].length
        },
        transaction => {
            for (const storeName of [
                STORE_TRADE_COMPANY_PROFILES,
                STORE_TRADE_CRAFTERS,
                STORE_TRADE_ORDERS,
                STORE_TRADE_ORDER_CRAFT_SNAPSHOTS,
                STORE_TRADE_PAYROLL_DRAFTS
            ]) {
                for (const record of snapshot[storeName]) {
                    transaction.objectStore(storeName).put(record);
                }
            }
        },
        '[IndexedDB] Company storage migration aborted.');
}

async function initPersonalDatabase() {
    if (personalDb) return personalDb;
    personalInitialization ??= (async () => {
        const database = await openSpecializedDatabase(
            PERSONAL_DB_NAME,
            PERSONAL_DB_VERSION,
            createPersonalSchema);
        try {
            await migratePersonalDatabase(database);
            personalDb = database;
            return database;
        } catch (error) {
            database.close();
            throw error;
        }
    })();
    try {
        return await personalInitialization;
    } catch (error) {
        personalInitialization = null;
        throw error;
    }
}

async function initMarketDatabase() {
    if (marketDb) return marketDb;
    marketInitialization ??= (async () => {
        const database = await openSpecializedDatabase(
            MARKET_DB_NAME,
            MARKET_DB_VERSION,
            createMarketSchema);
        try {
            await migrateMarketDatabase(database);
            marketDb = database;
            return database;
        } catch (error) {
            database.close();
            throw error;
        }
    })();
    try {
        return await marketInitialization;
    } catch (error) {
        marketInitialization = null;
        throw error;
    }
}

async function initCompanyDatabase() {
    if (companyDb) return companyDb;
    companyInitialization ??= (async () => {
        const database = await openSpecializedDatabase(
            COMPANY_DB_NAME,
            COMPANY_DB_VERSION,
            createCompanySchema);
        try {
            await migrateCompanyDatabase(database);
            companyDb = database;
            return database;
        } catch (error) {
            database.close();
            throw error;
        }
    })();
    try {
        return await companyInitialization;
    } catch (error) {
        companyInitialization = null;
        throw error;
    }
}

async function initDB() {
    return await initPersonalDatabase();
}

function formatIndexedDbError(error) {
    if (!error) {
        return 'Unknown IndexedDB error.';
    }

    if (error.message) {
        return error.message;
    }

    if (error.name) {
        return error.name;
    }

    return String(error);
}

function createTradeStoreDiagnostics(database, errorMessage = null) {
    return {
        databaseVersion: database?.version || 0,
        hasCompanyProfilesStore: Boolean(database?.objectStoreNames?.contains(STORE_TRADE_COMPANY_PROFILES)),
        hasCraftersStore: Boolean(database?.objectStoreNames?.contains(STORE_TRADE_CRAFTERS)),
        hasOrdersStore: Boolean(database?.objectStoreNames?.contains(STORE_TRADE_ORDERS)),
        hasOrderArchiveSummariesStore: Boolean(database?.objectStoreNames?.contains(STORE_TRADE_ORDER_ARCHIVE_SUMMARIES)),
        hasOrderCraftSnapshotsStore: Boolean(database?.objectStoreNames?.contains(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS)),
        hasPayrollDraftsStore: Boolean(database?.objectStoreNames?.contains(STORE_TRADE_PAYROLL_DRAFTS)),
        errorMessage
    };
}

function hasRequiredLegacyStores(database) {
    return database.objectStoreNames.contains(STORE_PLAN_COMPONENTS) &&
        database.objectStoreNames.contains(STORE_TRADE_COMPANY_PROFILES) &&
        database.objectStoreNames.contains(STORE_TRADE_CRAFTERS) &&
        database.objectStoreNames.contains(STORE_TRADE_ORDERS) &&
        database.objectStoreNames.contains(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS) &&
        database.objectStoreNames.contains(STORE_TRADE_PAYROLL_DRAFTS) &&
        database.objectStoreNames.contains(STORE_ENGINE_SESSION_MANIFESTS) &&
        database.objectStoreNames.contains(STORE_ENGINE_SESSION_REVISIONS) &&
        database.objectStoreNames.contains(STORE_ENGINE_SESSION_COMPONENTS);
}

function requireTradeStore(database, storeName) {
    if (!database.objectStoreNames.contains(storeName)) {
        throw new Error(
            `[IndexedDB] Missing required Trade store "${storeName}". ` +
            `Opened database v${database.version}; app requested v${DB_VERSION}. ` +
            'Close other FFXIV Craft Architect tabs and reload so the browser can finish the storage upgrade.');
    }
}

async function getTradeStoreDiagnostics() {
    try {
        const database = await initCompanyDatabase();
        return createTradeStoreDiagnostics(database);
    } catch (error) {
        return createTradeStoreDiagnostics(null, formatIndexedDbError(error));
    }
}

function toPlanSummary(planData) {
    const metadata = planData?.storedPlanMetadata ?? planData;
    const projectItems = Array.isArray(metadata.projectItems) ? metadata.projectItems : [];
    return {
        id: metadata.id,
        name: metadata.name || 'Saved Plan',
        modifiedAt: metadata.modifiedAt,
        savedAt: metadata.savedAt,
        dataCenter: metadata.dataCenter || 'Aether',
        itemCount: projectItems.length,
        linkedOrderId: metadata.linkedOrderId || null,
        sourceOrderId: metadata.sourceOrderId || null,
        topItems: projectItems
            .slice(0, PLAN_SUMMARY_TOP_ITEM_COUNT)
            .filter(item => item && typeof item.name === 'string' && item.name.length > 0)
            .map(item => ({ id: item.id || 0, name: item.name })),
        summaryVersion: PLAN_SUMMARY_VERSION
    };
}

function isCurrentPlanSummary(summary) {
    return (summary?.summaryVersion || 0) >= PLAN_SUMMARY_VERSION;
}

function isComponentStoredPlan(record) {
    return record?.schemaVersion === STORED_PLAN_SCHEMA_VERSION &&
        record.storedPlanMetadata &&
        record.componentRefs;
}

function createStoredPlanComponent(planId, field, payload) {
    return {
        id: `${planId}:${field}:${crypto.randomUUID()}`,
        schemaVersion: 1,
        planId,
        field,
        payload
    };
}

function createStoredPlanRecord(planData, previousRecord = null, changedFields = null) {
    const data = {
        ...planData,
        savedAt: planData.savedAt || new Date().toISOString(),
        modifiedAt: planData.modifiedAt || new Date().toISOString()
    };
    const metadata = { ...data };
    for (const field of STORED_PLAN_COMPONENT_FIELDS) {
        delete metadata[field];
    }

    const canReuse = isComponentStoredPlan(previousRecord) && changedFields instanceof Set;
    const componentRefs = {};
    const components = [];
    for (const field of STORED_PLAN_COMPONENT_FIELDS) {
        if (canReuse && !changedFields.has(field)) {
            componentRefs[field] = previousRecord.componentRefs[field] ?? null;
            continue;
        }
        const payload = data[field] ?? null;
        if (payload === null) {
            componentRefs[field] = null;
            continue;
        }
        const component = createStoredPlanComponent(data.id, field, payload);
        componentRefs[field] = component.id;
        components.push(component);
    }

    return {
        record: {
            id: data.id,
            schemaVersion: STORED_PLAN_SCHEMA_VERSION,
            name: metadata.name,
            modifiedAt: metadata.modifiedAt,
            savedAt: metadata.savedAt,
            storedPlanMetadata: metadata,
            componentRefs
        },
        components
    };
}

function deleteReplacedPlanComponents(componentStore, previousRecord, successorRecord) {
    if (!isComponentStoredPlan(previousRecord)) {
        return;
    }
    const retained = new Set(
        Object.values(successorRecord.componentRefs).filter(id => typeof id === 'string'));
    for (const componentId of Object.values(previousRecord.componentRefs)) {
        if (typeof componentId === 'string' && !retained.has(componentId)) {
            componentStore.delete(componentId);
        }
    }
}

function persistStoredPlanSuccessor(transaction, previousRecord, successor) {
    const planStore = transaction.objectStore(STORE_PLANS);
    const componentStore = transaction.objectStore(STORE_PLAN_COMPONENTS);
    deleteReplacedPlanComponents(componentStore, previousRecord, successor.record);
    for (const component of successor.components) {
        componentStore.put(component);
    }
    planStore.put(successor.record);
    transaction.objectStore(STORE_PLAN_SUMMARIES).put(toPlanSummary(successor.record));
}

function materializeStoredPlanRecord(transaction, record, onmaterialized) {
    if (!record || !isComponentStoredPlan(record)) {
        onmaterialized(record || null);
        return;
    }

    const storedPlan = { ...record.storedPlanMetadata };
    const componentStore = transaction.objectStore(STORE_PLAN_COMPONENTS);
    const fields = STORED_PLAN_COMPONENT_FIELDS.filter(
        field => typeof record.componentRefs[field] === 'string');
    for (const field of STORED_PLAN_COMPONENT_FIELDS) {
        if (!record.componentRefs[field]) {
            storedPlan[field] = null;
        }
    }
    if (fields.length === 0) {
        onmaterialized(storedPlan);
        return;
    }

    let remaining = fields.length;
    for (const field of fields) {
        const request = componentStore.get(record.componentRefs[field]);
        request.onerror = () => transaction.abort();
        request.onsuccess = () => {
            const component = request.result;
            if (!component || component.planId !== record.id || component.field !== field) {
                transaction.abort();
                return;
            }
            storedPlan[field] = component.payload;
            remaining--;
            if (remaining === 0) {
                onmaterialized(storedPlan);
            }
        };
    }
}

/**
 * Save a plan to IndexedDB
 */
async function savePlan(planData) {
    const database = await initDB();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_PLANS, STORE_PLAN_COMPONENTS, STORE_PLAN_SUMMARIES],
            'readwrite');
        const store = transaction.objectStore(STORE_PLANS);
        const request = store.get(planData.id);

        request.onerror = () => transaction.abort();
        request.onsuccess = () =>
            persistStoredPlanSuccessor(
                transaction,
                request.result,
                createStoredPlanRecord(planData));

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

/**
 * Load a plan by ID
 */
async function loadPlan(planId) {
    const database = await initDB();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_PLANS, STORE_PLAN_COMPONENTS],
            'readonly');
        const store = transaction.objectStore(STORE_PLANS);
        const request = store.get(planId);
        let materialized = null;

        request.onsuccess = () =>
            materializeStoredPlanRecord(transaction, request.result, value => {
                materialized = value;
            });
        request.onerror = () => transaction.abort();
        transaction.oncomplete = () => resolve(materialized);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) =>
            reject(transaction.error || event.target?.error || new Error('Saved plan is incomplete.'));
    });
}

async function patchStoredPlan(planId, planPatch) {
    const database = await initDB();

    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_PLANS, STORE_PLAN_COMPONENTS, STORE_PLAN_SUMMARIES],
            'readwrite');
        const store = transaction.objectStore(STORE_PLANS);
        const request = store.get(planId);

        request.onerror = () => transaction.abort();
        request.onsuccess = () => {
            const previous = request.result;
            if (!previous) {
                resolve(false);
                return;
            }
            const base = isComponentStoredPlan(previous)
                ? previous.storedPlanMetadata
                : previous;
            const patch = { ...planPatch, modifiedAt: new Date().toISOString() };
            const changedFields = new Set(
                STORED_PLAN_COMPONENT_FIELDS.filter(field =>
                    Object.prototype.hasOwnProperty.call(patch, field)));
            persistStoredPlanSuccessor(
                transaction,
                previous,
                createStoredPlanRecord(
                    { ...base, ...patch },
                    previous,
                    changedFields));
        };

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

/**
 * Patch market analysis fields without transferring or rewriting the full plan payload.
 */
async function patchMarketAnalysis(
    planId,
    marketPlansJson,
    marketItemAnalysesJson,
    marketIntelligenceJson,
    recommendationMode,
    marketAnalysisLens,
    marketAnalysisRecipeBasisJson,
    marketAnalysisScopeSnapshotJson) {
    return await patchStoredPlan(planId, {
        marketPlansJson,
        marketIntelligenceJson,
        marketItemAnalysesJson,
        marketAnalysisRecipeBasisJson,
        marketAnalysisScopeSnapshotJson,
        procurementRouteJson: null,
        savedRecommendationMode: recommendationMode,
        savedMarketAnalysisLens: marketAnalysisLens
    });
}

/**
 * Patch plan decisions and the procurement route without transferring the
 * large market-evidence payload back through WebAssembly interop.
 */
async function patchPlanAndProcurementRoute(planId, planPatch) {
    return await patchStoredPlan(planId, planPatch);
}

/**
 * Load all plans (sorted by modified date, newest first)
 */
async function loadAllPlans() {
    const database = await initDB();
    const planIds = await new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_PLANS], 'readonly');
        const store = transaction.objectStore(STORE_PLANS);
        const index = store.index('modifiedAt');
        const request = index.openCursor(null, 'prev');
        
        const ids = [];
        
        request.onsuccess = (event) => {
            const cursor = event.target.result;
            if (cursor) {
                ids.push(cursor.primaryKey);
                cursor.continue();
            } else {
                resolve(ids);
            }
        };
        
        request.onerror = () => reject(request.error);
    });
    return await Promise.all(planIds.map(planId => loadPlan(planId)));
}

/**
 * Load plan summaries (sorted by modified date, newest first)
 */
async function loadPlanSummaries() {
    const database = await initDB();

    let summaries = await readPlanSummaries(database);
    const planCount = await countStoreRecords(database, STORE_PLANS);
    if (summaries.length >= planCount && summaries.every(isCurrentPlanSummary)) {
        return summaries;
    }

    // Idempotent backfill: rewrites every summary from its plan metadata record.
    // The summaryVersion stamped on each rewritten summary is the completion
    // marker, so this only reruns if an older module wrote a summary since.
    const outdated = summaries.filter(summary => !isCurrentPlanSummary(summary)).length;
    await rebuildPlanSummaries(database);
    summaries = await readPlanSummaries(database);
    console.info(
        `[IndexedDB] Rebuilt ${summaries.length} plan summaries ` +
        `(${outdated} outdated, ${planCount} plans).`);
    return summaries;
}

/**
 * Patch stored-plan metadata (never component payloads) of an unlinked plan.
 * Returns false when the plan is missing or linked to an order.
 */
async function patchUnlinkedPlanMetadata(planId, metadataPatch) {
    const patch = metadataPatch || {};
    for (const field of [...STORED_PLAN_COMPONENT_FIELDS, 'id', 'linkedOrderId']) {
        if (Object.prototype.hasOwnProperty.call(patch, field)) {
            throw new Error(`Plan metadata patch cannot change "${field}".`);
        }
    }

    const database = await initDB();
    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_PLANS, STORE_PLAN_COMPONENTS, STORE_PLAN_SUMMARIES],
            'readwrite');
        const request = transaction.objectStore(STORE_PLANS).get(planId);
        let patched = false;

        request.onerror = () => transaction.abort();
        request.onsuccess = () => {
            const previous = request.result;
            if (!previous) {
                return;
            }
            const base = isComponentStoredPlan(previous)
                ? previous.storedPlanMetadata
                : previous;
            if (base.linkedOrderId) {
                return;
            }
            persistStoredPlanSuccessor(
                transaction,
                previous,
                createStoredPlanRecord(
                    { ...base, ...patch, modifiedAt: new Date().toISOString() },
                    previous,
                    new Set()));
            patched = true;
        };

        transaction.oncomplete = () => resolve(patched);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

/**
 * Delete several plans in one transaction. Plans whose linkedOrderId is in
 * protectedLinkedOrderIds are left untouched and reported as skipped.
 */
async function deletePlansBatch(planIds, protectedLinkedOrderIds) {
    const database = await initDB();
    const protectedOrders = new Set(
        (protectedLinkedOrderIds || []).map(id => String(id).toLowerCase()));

    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_PLANS, STORE_PLAN_COMPONENTS, STORE_PLAN_SUMMARIES],
            'readwrite');
        const store = transaction.objectStore(STORE_PLANS);
        const componentStore = transaction.objectStore(STORE_PLAN_COMPONENTS);
        const summaryStore = transaction.objectStore(STORE_PLAN_SUMMARIES);
        const result = { deletedIds: [], skippedIds: [], missingIds: [] };

        for (const planId of planIds || []) {
            const request = store.get(planId);
            request.onerror = () => transaction.abort();
            request.onsuccess = () => {
                const record = request.result;
                if (!record) {
                    summaryStore.delete(planId);
                    result.missingIds.push(planId);
                    return;
                }
                const metadata = isComponentStoredPlan(record)
                    ? record.storedPlanMetadata
                    : record;
                if (metadata.linkedOrderId &&
                    protectedOrders.has(String(metadata.linkedOrderId).toLowerCase())) {
                    result.skippedIds.push(planId);
                    return;
                }
                for (const componentId of Object.values(record.componentRefs ?? {})) {
                    if (typeof componentId === 'string') {
                        componentStore.delete(componentId);
                    }
                }
                store.delete(planId);
                summaryStore.delete(planId);
                result.deletedIds.push(planId);
            };
        }

        transaction.oncomplete = () => resolve(result);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function saveStoreRecord(storeName, record) {
    const database = await initCompanyDatabase();
    requireTradeStore(database, storeName);

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([storeName], 'readwrite');
        const store = transaction.objectStore(storeName);
        store.put(record);

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function saveStoreRecordsBatch(storeName, records) {
    const database = await initCompanyDatabase();
    requireTradeStore(database, storeName);

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([storeName], 'readwrite');
        const store = transaction.objectStore(storeName);
        for (const record of records || []) {
            store.put(record);
        }

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function loadStoreRecords(storeName) {
    const database = await initCompanyDatabase();
    requireTradeStore(database, storeName);

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([storeName], 'readonly');
        const store = transaction.objectStore(storeName);
        const request = store.openCursor();
        const records = [];

        request.onsuccess = (event) => {
            const cursor = event.target.result;
            if (cursor) {
                records.push(cursor.value);
                cursor.continue();
            } else {
                resolve(records);
            }
        };

        request.onerror = () => reject(request.error);
    });
}

async function loadStoreRecord(storeName, id) {
    const database = await initCompanyDatabase();
    requireTradeStore(database, storeName);

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([storeName], 'readonly');
        const store = transaction.objectStore(storeName);
        const request = store.get(id);

        request.onsuccess = () => resolve(request.result || null);
        request.onerror = () => reject(request.error);
    });
}

async function deleteStoreRecord(storeName, id) {
    const database = await initCompanyDatabase();
    requireTradeStore(database, storeName);

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([storeName], 'readwrite');
        const store = transaction.objectStore(storeName);
        store.delete(id);

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function saveTradeCompanyProfile(profile) {
    return await saveStoreRecord(STORE_TRADE_COMPANY_PROFILES, profile);
}

async function loadTradeCompanyProfiles() {
    const profiles = await loadStoreRecords(STORE_TRADE_COMPANY_PROFILES);
    return profiles.sort((a, b) => String(b.updatedAtUtc || '').localeCompare(String(a.updatedAtUtc || '')));
}

async function deleteTradeCompanyProfile(companyProfileId) {
    return await deleteStoreRecord(STORE_TRADE_COMPANY_PROFILES, companyProfileId);
}

async function saveTradeCrafter(crafter) {
    return await saveStoreRecord(STORE_TRADE_CRAFTERS, crafter);
}

async function saveTradeCraftersBatch(crafters) {
    return await saveStoreRecordsBatch(STORE_TRADE_CRAFTERS, crafters);
}

async function loadTradeCrafters(companyProfileId) {
    const crafters = await loadStoreRecords(STORE_TRADE_CRAFTERS);
    return crafters
        .filter(crafter => crafter.companyProfileId === companyProfileId)
        .sort((a, b) => String(a.displayName || '').localeCompare(String(b.displayName || '')));
}

async function deleteTradeCrafter(crafterId) {
    return await deleteStoreRecord(STORE_TRADE_CRAFTERS, crafterId);
}

async function saveTradeOrder(order) {
    return await saveStoreRecord(STORE_TRADE_ORDERS, order);
}

async function saveTradeOrdersBatch(orders) {
    return await saveStoreRecordsBatch(STORE_TRADE_ORDERS, orders);
}

async function applyHostedTradeOrderState(
    order,
    orderId,
    revisionKey,
    revisionValue,
    deleteOrder) {
    const database = await initCompanyDatabase();
    requireTradeStore(database, STORE_TRADE_ORDERS);
    requireTradeStore(database, STORE_HOSTED_OWNER_STATE);
    if (!deleteOrder && (!order || order.id !== orderId)) {
        throw new Error('Hosted Trade order state omitted its exact order identity.');
    }

    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_TRADE_ORDERS, STORE_HOSTED_OWNER_STATE],
            'readwrite');
        const orderStore = transaction.objectStore(STORE_TRADE_ORDERS);
        const ownerStateStore = transaction.objectStore(STORE_HOSTED_OWNER_STATE);
        let accepted = true;
        const request = ownerStateStore.get(revisionKey);
        request.onerror = () => transaction.abort();
        request.onsuccess = () => {
            const currentRevision = parseHostedRevision(request.result?.value);
            const nextRevision = parseHostedRevision(revisionValue);
            if (nextRevision === null ||
                currentRevision !== null && currentRevision > nextRevision) {
                accepted = false;
                return;
            }
            if (currentRevision === nextRevision) return;
            if (deleteOrder) orderStore.delete(orderId);
            else orderStore.put(order);
            ownerStateStore.put({ key: revisionKey, value: revisionValue });
        };
        transaction.oncomplete = () => resolve(accepted);
        transaction.onerror = event => reject(transaction.error || event.target?.error);
        transaction.onabort = event => reject(transaction.error || event.target?.error);
    });
}

async function applyHostedOwnerVerificationBatch(
    orders,
    settings,
    deletedSettingKeys,
    expectedSettings) {
    const expectedKeys = Object.keys(expectedSettings || {});
    const fallbackSettings = await loadSettingsSubset(expectedKeys);
    const database = await initCompanyDatabase();
    requireTradeStore(database, STORE_TRADE_ORDERS);
    requireTradeStore(database, STORE_HOSTED_OWNER_STATE);

    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_TRADE_ORDERS, STORE_HOSTED_OWNER_STATE],
            'readwrite');
        const orderStore = transaction.objectStore(STORE_TRADE_ORDERS);
        const ownerStateStore = transaction.objectStore(STORE_HOSTED_OWNER_STATE);
        const expectedEntries = Object.entries(expectedSettings || {});
        let remaining = expectedEntries.length;
        let matches = true;
        let writesStarted = false;

        const writeWhenReady = () => {
            if (remaining !== 0 || writesStarted) return;
            writesStarted = true;
            if (!matches) return;
            for (const order of orders || []) orderStore.put(order);
            for (const [key, value] of Object.entries(settings || {})) {
                ownerStateStore.put({ key, value });
            }
            for (const key of deletedSettingKeys || []) ownerStateStore.delete(key);
        };

        if (expectedEntries.length === 0) writeWhenReady();
        for (const [key, expectedValue] of expectedEntries) {
            const request = ownerStateStore.get(key);
            request.onerror = () => transaction.abort();
            request.onsuccess = () => {
                const actualValue = newestHostedOwnerValue(
                    key,
                    request.result?.value,
                    fallbackSettings[key]);
                if (actualValue !== expectedValue) matches = false;
                remaining--;
                writeWhenReady();
            };
        }

        transaction.oncomplete = () => resolve(matches);
        transaction.onerror = event => reject(transaction.error || event.target?.error);
        transaction.onabort = event => reject(transaction.error || event.target?.error);
    });
}

function newestHostedOwnerValue(key, ownerValue, fallbackValue) {
    if (!String(key).includes('.objectRevision.tradeOrders.')) {
        return ownerValue ?? fallbackValue;
    }
    const ownerRevision = parseHostedRevision(ownerValue);
    const fallbackRevision = parseHostedRevision(fallbackValue);
    if (ownerRevision === null) return fallbackValue;
    if (fallbackRevision === null) return ownerValue;
    return ownerRevision >= fallbackRevision ? ownerValue : fallbackValue;
}

function parseHostedRevision(value) {
    try {
        const parsed = JSON.parse(value);
        return Number.isSafeInteger(parsed) && parsed >= 0 ? parsed : null;
    } catch {
        return null;
    }
}

async function loadSettingsSubset(keys) {
    const distinctKeys = [...new Set((keys || []).filter(key => typeof key === 'string'))];
    if (distinctKeys.length === 0) return {};
    const database = await initDB();
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_SETTINGS], 'readonly');
        const store = transaction.objectStore(STORE_SETTINGS);
        const values = {};
        let remaining = distinctKeys.length;
        for (const key of distinctKeys) {
            const request = store.get(key);
            request.onerror = () => transaction.abort();
            request.onsuccess = () => {
                if (request.result) values[key] = request.result.value;
                remaining--;
                if (remaining === 0) resolve(values);
            };
        }
        transaction.onerror = event => reject(transaction.error || event.target?.error);
        transaction.onabort = event => reject(transaction.error || event.target?.error);
    });
}

async function loadHostedOwnerSettings(keys) {
    const distinctKeys = [...new Set((keys || []).filter(key => typeof key === 'string'))];
    if (distinctKeys.length === 0) return {};
    const fallback = await loadSettingsSubset(distinctKeys);
    const database = await initCompanyDatabase();
    requireTradeStore(database, STORE_HOSTED_OWNER_STATE);
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_HOSTED_OWNER_STATE], 'readonly');
        const store = transaction.objectStore(STORE_HOSTED_OWNER_STATE);
        const values = { ...fallback };
        let remaining = distinctKeys.length;
        for (const key of distinctKeys) {
            const request = store.get(key);
            request.onerror = () => transaction.abort();
            request.onsuccess = () => {
                if (request.result) values[key] = request.result.value;
                remaining--;
                if (remaining === 0) resolve(values);
            };
        }
        transaction.onerror = event => reject(transaction.error || event.target?.error);
        transaction.onabort = event => reject(transaction.error || event.target?.error);
    });
}

async function loadTradeOrders(companyProfileId) {
    const orders = await loadStoreRecords(STORE_TRADE_ORDERS);
    return orders
        .filter(order => order.companyProfileId === companyProfileId)
        .sort((a, b) => String(b.commissionedAtUtc || '').localeCompare(String(a.commissionedAtUtc || '')));
}

async function loadAllTradeOrders() {
    const orders = await loadStoreRecords(STORE_TRADE_ORDERS);
    return orders.sort((a, b) => String(b.commissionedAtUtc || '').localeCompare(String(a.commissionedAtUtc || '')));
}

async function loadTradeOrder(orderId) {
    return await loadStoreRecord(STORE_TRADE_ORDERS, orderId);
}

async function deleteTradeOrder(orderId) {
    return await deleteStoreRecord(STORE_TRADE_ORDERS, orderId);
}

async function saveTradeOrderArchiveSummary(summary) {
    return await saveStoreRecord(STORE_TRADE_ORDER_ARCHIVE_SUMMARIES, summary);
}

async function loadTradeOrderArchiveSummaries() {
    return await loadStoreRecords(STORE_TRADE_ORDER_ARCHIVE_SUMMARIES);
}

async function deleteTradeOrderArchiveSummary(orderId) {
    return await deleteStoreRecord(STORE_TRADE_ORDER_ARCHIVE_SUMMARIES, orderId);
}

async function saveTradeOrderCraftSnapshot(snapshot) {
    return await saveStoreRecord(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS, snapshot);
}

async function loadTradeOrderCraftSnapshot(snapshotId) {
    return await loadStoreRecord(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS, snapshotId);
}

async function loadTradeOrderCraftSnapshotsForCompany(companyProfileId) {
    const snapshots = await loadStoreRecords(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS);
    return snapshots
        .filter(snapshot => snapshot.companyProfileId === companyProfileId)
        .sort((a, b) => String(b.updatedAtUtc || '').localeCompare(String(a.updatedAtUtc || '')));
}

async function deleteTradeOrderCraftSnapshot(snapshotId) {
    return await deleteStoreRecord(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS, snapshotId);
}

async function loadAllTradeOrderCraftSnapshots() {
    return await loadStoreRecords(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS);
}

async function deleteTradeOrderCraftSnapshotsForOrder(orderId) {
    const database = await initCompanyDatabase();
    requireTradeStore(database, STORE_TRADE_ORDER_CRAFT_SNAPSHOTS);
    const snapshots = await loadStoreRecords(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS);
    const ids = snapshots
        .filter(snapshot => snapshot.orderId === orderId)
        .map(snapshot => snapshot.id);

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_TRADE_ORDER_CRAFT_SNAPSHOTS], 'readwrite');
        const store = transaction.objectStore(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS);
        for (const id of ids) {
            store.delete(id);
        }
        transaction.oncomplete = () => resolve(ids.length);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function clearTradeOrderCraftSnapshots() {
    const database = await initCompanyDatabase();
    requireTradeStore(database, STORE_TRADE_ORDER_CRAFT_SNAPSHOTS);
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_TRADE_ORDER_CRAFT_SNAPSHOTS], 'readwrite');
        transaction.objectStore(STORE_TRADE_ORDER_CRAFT_SNAPSHOTS).clear();
        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function clearLegacyTradeCommissionStores() {
    const database = await initLegacyDB();
    const storeNames = [
        STORE_TRADE_ORDERS,
        STORE_TRADE_ORDER_CRAFT_SNAPSHOTS,
        STORE_TRADE_PAYROLL_DRAFTS
    ].filter(storeName => database.objectStoreNames.contains(storeName));

    if (storeNames.length === 0) {
        return true;
    }

    return new Promise((resolve, reject) => {
        const transaction = database.transaction(storeNames, 'readwrite');
        for (const storeName of storeNames) {
            transaction.objectStore(storeName).clear();
        }
        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function saveTradePayrollDraft(draft) {
    return await saveStoreRecord(STORE_TRADE_PAYROLL_DRAFTS, draft);
}

async function saveTradePayrollDraftsBatch(drafts) {
    return await saveStoreRecordsBatch(STORE_TRADE_PAYROLL_DRAFTS, drafts);
}

async function loadTradePayrollDrafts(companyProfileId) {
    const drafts = await loadStoreRecords(STORE_TRADE_PAYROLL_DRAFTS);
    return drafts
        .filter(draft => draft.companyProfileId === companyProfileId)
        .sort((a, b) => String(b.updatedAtUtc || '').localeCompare(String(a.updatedAtUtc || '')));
}

async function deleteTradePayrollDraft(draftId) {
    return await deleteStoreRecord(STORE_TRADE_PAYROLL_DRAFTS, draftId);
}

async function readPlanSummaries(database) {
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_PLAN_SUMMARIES], 'readonly');
        const store = transaction.objectStore(STORE_PLAN_SUMMARIES);
        const index = store.index('modifiedAt');
        const request = index.openCursor(null, 'prev');

        const summaries = [];

        request.onsuccess = (event) => {
            const cursor = event.target.result;
            if (cursor) {
                summaries.push(cursor.value);
                cursor.continue();
            } else {
                resolve(summaries);
            }
        };

        request.onerror = () => reject(request.error);
    });
}

async function countStoreRecords(database, storeName) {
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([storeName], 'readonly');
        const store = transaction.objectStore(storeName);
        const request = store.count();

        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    });
}

async function rebuildPlanSummaries(database) {
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_PLANS, STORE_PLAN_SUMMARIES], 'readwrite');
        const planStore = transaction.objectStore(STORE_PLANS);
        const summaryStore = transaction.objectStore(STORE_PLAN_SUMMARIES);
        const clearRequest = summaryStore.clear();

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);

        clearRequest.onsuccess = () => {
            const request = planStore.openCursor();
            request.onsuccess = (event) => {
                const cursor = event.target.result;
                if (!cursor) {
                    return;
                }

                summaryStore.put(toPlanSummary(cursor.value));
                cursor.continue();
            };
        };
    });
}

/**
 * Delete a plan by ID
 */
async function deletePlan(planId) {
    const database = await initDB();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_PLANS, STORE_PLAN_COMPONENTS, STORE_PLAN_SUMMARIES],
            'readwrite');
        const store = transaction.objectStore(STORE_PLANS);
        const componentStore = transaction.objectStore(STORE_PLAN_COMPONENTS);
        const summaryStore = transaction.objectStore(STORE_PLAN_SUMMARIES);
        const request = store.get(planId);

        request.onerror = () => transaction.abort();
        request.onsuccess = () => {
            for (const componentId of Object.values(request.result?.componentRefs ?? {})) {
                if (typeof componentId === 'string') {
                    componentStore.delete(componentId);
                }
            }
            store.delete(planId);
            summaryStore.delete(planId);
        };

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

/**
 * Save a setting
 */
async function saveSetting(key, value) {
    const database = await initDB();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_SETTINGS], 'readwrite');
        const store = transaction.objectStore(STORE_SETTINGS);
        store.put({ key, value });

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

/**
 * Load a setting
 */
async function loadSetting(key) {
    const database = await initDB();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_SETTINGS], 'readonly');
        const store = transaction.objectStore(STORE_SETTINGS);
        const request = store.get(key);
        
        request.onsuccess = () => {
            const result = request.result;
            resolve(result ? result.value : null);
        };
        request.onerror = () => reject(request.error);
    });
}

async function loadAllSettings() {
    const database = await initDB();

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_SETTINGS], 'readonly');
        const store = transaction.objectStore(STORE_SETTINGS);
        const request = store.openCursor();
        const settings = {};

        request.onsuccess = (event) => {
            const cursor = event.target.result;
            if (cursor) {
                settings[cursor.value.key] = cursor.value.value;
                cursor.continue();
            } else {
                resolve(settings);
            }
        };
        request.onerror = () => reject(request.error);
    });
}

/**
 * Load every setting whose key starts with prefix, in one read.
 */
async function loadSettingsWithPrefix(prefix) {
    if (typeof prefix !== 'string' || prefix.length === 0) return {};
    const database = await initDB();

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_SETTINGS], 'readonly');
        const store = transaction.objectStore(STORE_SETTINGS);
        const request = store.getAll(IDBKeyRange.bound(prefix, prefix + '￿'));
        request.onsuccess = () => {
            const settings = {};
            for (const record of request.result || []) {
                if (record && typeof record.key === 'string') settings[record.key] = record.value;
            }
            resolve(settings);
        };
        request.onerror = () => reject(request.error);
    });
}

async function deleteSettings(keys) {
    const distinctKeys = [...new Set((keys || []).filter(key => typeof key === 'string'))];
    if (distinctKeys.length === 0) return true;
    const database = await initDB();

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_SETTINGS], 'readwrite');
        const store = transaction.objectStore(STORE_SETTINGS);
        for (const key of distinctKeys) {
            store.delete(key);
        }

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function saveSettingsBatch(settings) {
    const database = await initDB();

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_SETTINGS], 'readwrite');
        const store = transaction.objectStore(STORE_SETTINGS);
        for (const [key, value] of Object.entries(settings || {})) {
            store.put({ key, value });
        }

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function saveSettingsWhenSettingsMatchAndRevisionNotNewer(
    settings,
    expectedSettings,
    revisionKey,
    revisionValue) {
    const database = await initDB();

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_SETTINGS], 'readwrite');
        const store = transaction.objectStore(STORE_SETTINGS);
        const expectedEntries = Object.entries(expectedSettings || {});
        let remaining = expectedEntries.length + 1;
        let matches = true;
        let storedRevision = 0n;
        let outcome = 1;

        const finishComparison = () => {
            if (remaining !== 0) {
                return;
            }

            if (!matches) {
                outcome = 0;
                return;
            }

            if (storedRevision > BigInt(revisionValue)) {
                outcome = 2;
                return;
            }

            for (const [settingKey, settingValue] of Object.entries(settings || {})) {
                store.put({ key: settingKey, value: settingValue });
            }
        };

        for (const [expectedKey, expectedValue] of expectedEntries) {
            const request = store.get(expectedKey);
            request.onerror = () => transaction.abort();
            request.onsuccess = () => {
                if (request.result?.value !== expectedValue) {
                    matches = false;
                }

                remaining--;
                finishComparison();
            };
        }

        const revisionRequest = store.get(revisionKey);
        revisionRequest.onerror = () => transaction.abort();
        revisionRequest.onsuccess = () => {
            try {
                storedRevision = BigInt(revisionRequest.result?.value ?? '0');
                remaining--;
                finishComparison();
            } catch {
                transaction.abort();
            }
        };

        transaction.oncomplete = () => resolve(outcome);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

async function savePlansBatch(plans) {
    const database = await initDB();

    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_PLANS, STORE_PLAN_COMPONENTS, STORE_PLAN_SUMMARIES],
            'readwrite');
        const store = transaction.objectStore(STORE_PLANS);
        for (const plan of plans || []) {
            const request = store.get(plan.id);
            request.onerror = () => transaction.abort();
            request.onsuccess = () =>
                persistStoredPlanSuccessor(
                    transaction,
                    request.result,
                    createStoredPlanRecord(plan));
        }

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

/**
 * Clear all plans
 */
async function clearAllPlans() {
    const database = await initDB();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction(
            [STORE_PLANS, STORE_PLAN_COMPONENTS, STORE_PLAN_SUMMARIES],
            'readwrite');
        const store = transaction.objectStore(STORE_PLANS);
        const componentStore = transaction.objectStore(STORE_PLAN_COMPONENTS);
        const summaryStore = transaction.objectStore(STORE_PLAN_SUMMARIES);
        store.clear();
        componentStore.clear();
        summaryStore.clear();

        transaction.oncomplete = () => resolve(true);
        transaction.onerror = (event) => reject(transaction.error || event.target?.error);
        transaction.onabort = (event) => reject(transaction.error || event.target?.error);
    });
}

/**
 * Clear entire market cache
 */
async function clearMarketCache() {
    const database = await initMarketDatabase();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readwrite');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        const request = store.clear();
        
        request.onsuccess = () => {
            console.log('[IndexedDB] Cleared entire market cache');
            resolve(true);
        };
        request.onerror = () => reject(request.error);
    });
}

/**
 * Save market data to cache (using Unix timestamp)
 */
async function saveMarketData(key, data) {
    const database = await initMarketDatabase();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readwrite');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        
        // Use Unix timestamp (seconds since epoch) for safe serialization
        const cacheEntry = {
            key: key,
            itemId: data.itemId,
            dataCenter: data.dataCenter,
            fetchedAtUnix: data.fetchedAtUnix,  // Unix timestamp in seconds
            lastUploadTimeUnixMilliseconds: data.lastUploadTimeUnixMilliseconds,
            dcAvgPrice: data.dcAvgPrice,
            hqAvgPrice: data.hqAvgPrice,
            worlds: data.worlds
        };
        
        const request = store.put(cacheEntry);
        
        request.onsuccess = () => {
            console.log('[IndexedDB] Saved market data for', key, 'timestamp:', cacheEntry.fetchedAtUnix);
            resolve(true);
        };
        request.onerror = () => {
            console.error('[IndexedDB] Failed to save market data:', request.error);
            reject(request.error);
        };
    });
}

/**
 * Save multiple market data entries to cache in one transaction.
 * Entries are objects shaped as { key, data } from IndexedDbMarketCacheService.
 */
async function saveMarketDataBatch(entries) {
    const database = await initMarketDatabase();
    const batchEntries = entries || [];

    if (batchEntries.length === 0) {
        return true;
    }

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readwrite');
        const store = transaction.objectStore(STORE_MARKET_CACHE);

        transaction.oncomplete = () => {
            console.log('[IndexedDB] Saved market data batch:', batchEntries.length);
            resolve(true);
        };
        transaction.onerror = () => {
            console.error('[IndexedDB] Failed to save market data batch:', transaction.error);
            reject(transaction.error);
        };
        transaction.onabort = () => {
            console.error('[IndexedDB] Market data batch transaction aborted:', transaction.error);
            reject(transaction.error);
        };

        for (const batchEntry of batchEntries) {
            const data = batchEntry?.data ?? batchEntry?.Data;
            const key = batchEntry?.key ?? batchEntry?.Key ?? data?.key;
            if (!key || !data) {
                transaction.abort();
                reject(new Error('Invalid market data batch entry.'));
                return;
            }

            const cacheEntry = {
                key: key,
                itemId: data.itemId,
                dataCenter: data.dataCenter,
                fetchedAtUnix: data.fetchedAtUnix,
                lastUploadTimeUnixMilliseconds: data.lastUploadTimeUnixMilliseconds,
                dcAvgPrice: data.dcAvgPrice,
                hqAvgPrice: data.hqAvgPrice,
                worlds: data.worlds
            };

            store.put(cacheEntry);
        }
    });
}

/**
 * Merge and save multiple market data entries in one readwrite transaction.
 * For each { key, data }, the stored entry is read and, while it is within the
 * retained-evidence horizon (fetchedAtUnix > retainedCutoffUnix), any world whose
 * stored evidence is strictly newer than the incoming world's replaces it. This is
 * MarketEvidenceCacheMerger.PreferNewestWorldEvidence, done next to the store so the
 * caller never reads entries back across interop before writing them.
 * @param {Array<{key: string, data: object}>} entries
 * @param {number} retainedCutoffUnix - Unix seconds; older stored entries are not merged
 */
async function mergeAndSaveMarketDataBatch(entries, retainedCutoffUnix) {
    const database = await initMarketDatabase();
    const batchEntries = entries || [];

    if (batchEntries.length === 0) {
        return true;
    }

    const sameWorld = (left, right) =>
        left.worldId != null && right.worldId != null
            ? left.worldId === right.worldId
            : String(left.worldName ?? '').toLowerCase() === String(right.worldName ?? '').toLowerCase();
    const evidenceTime = (world, fetchedAtUnix) =>
        world.observedAtUnixMilliseconds ?? world.lastUploadTimeUnixMilliseconds ?? fetchedAtUnix * 1000;

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readwrite');
        const store = transaction.objectStore(STORE_MARKET_CACHE);

        transaction.oncomplete = () => {
            console.log('[IndexedDB] Merged and saved market data batch:', batchEntries.length);
            resolve(true);
        };
        transaction.onerror = () => {
            console.error('[IndexedDB] Failed to merge and save market data batch:', transaction.error);
            reject(transaction.error);
        };
        transaction.onabort = () => {
            console.error('[IndexedDB] Market data merge batch transaction aborted:', transaction.error);
            reject(transaction.error);
        };

        for (const batchEntry of batchEntries) {
            const data = batchEntry?.data ?? batchEntry?.Data;
            const key = batchEntry?.key ?? batchEntry?.Key ?? data?.key;
            if (!key || !data) {
                transaction.abort();
                reject(new Error('Invalid market data batch entry.'));
                return;
            }

            const incoming = {
                key: key,
                itemId: data.itemId,
                dataCenter: data.dataCenter,
                fetchedAtUnix: data.fetchedAtUnix,
                lastUploadTimeUnixMilliseconds: data.lastUploadTimeUnixMilliseconds,
                dcAvgPrice: data.dcAvgPrice,
                hqAvgPrice: data.hqAvgPrice,
                worlds: Array.isArray(data.worlds) ? data.worlds.slice() : []
            };

            const request = store.get(key);
            request.onsuccess = () => {
                const existing = request.result;
                if (existing) {
                    const existingUnix = getFetchedAtUnix(existing);
                    const retainedWorlds = Array.isArray(existing.worlds) ? existing.worlds : [];
                    if (existingUnix > retainedCutoffUnix && retainedWorlds.length > 0 && incoming.worlds.length > 0) {
                        for (let index = 0; index < incoming.worlds.length; index++) {
                            const incomingWorld = incoming.worlds[index];
                            const retainedWorld = retainedWorlds.find(world => sameWorld(world, incomingWorld));
                            if (retainedWorld &&
                                evidenceTime(retainedWorld, existingUnix) > evidenceTime(incomingWorld, incoming.fetchedAtUnix)) {
                                incoming.worlds[index] = retainedWorld;
                            }
                        }
                    }
                }
                store.put(incoming);
            };
            request.onerror = () => {
                console.error('[IndexedDB] Failed to read market data before merge for', key, request.error);
            };
        }
    });
}

/**
 * Load market data from cache
 * Normalizes old format (fetchedAt string) to new format (fetchedAtUnix number)
 */
async function loadMarketData(key) {
    const database = await initMarketDatabase();
    
    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readonly');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        const request = store.get(key);
        
        request.onsuccess = () => {
            const result = request.result;
            if (result) {
                // Normalize old format to new format
                const unix = getFetchedAtUnix(result);
                if (unix > 0) {
                    result.fetchedAtUnix = unix;
                }
                console.log('[IndexedDB] Loaded market data for', key, 'timestamp:', result.fetchedAtUnix);
            }
            resolve(result || null);
        };
        request.onerror = () => {
            console.error('[IndexedDB] Failed to load market data:', request.error);
            reject(request.error);
        };
    });
}

/**
 * Load freshness metadata (key + fetchedAtUnix) for market cache entries.
 * Freshness probes only need timestamps; this keeps full world/listing payloads
 * off the JS interop boundary when no market data has to be deserialized.
 * @param {string[]} keys - Market cache keys in itemId@dataCenter format
 */
async function getMarketDataFreshness(keys) {
    const database = await initMarketDatabase();
    const uniqueKeys = Array.from(new Set(keys || []));

    if (uniqueKeys.length === 0) {
        return [];
    }

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readonly');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        const results = [];

        transaction.oncomplete = () => {
            resolve(results);
        };
        transaction.onerror = () => {
            console.error('[IndexedDB] Failed to load market data freshness:', transaction.error);
            reject(transaction.error);
        };
        transaction.onabort = () => {
            console.error('[IndexedDB] Freshness load transaction aborted:', transaction.error);
            reject(transaction.error);
        };

        for (const key of uniqueKeys) {
            const request = store.get(key);

            request.onsuccess = () => {
                const result = request.result;
                if (!result) {
                    return;
                }

                results.push({ key, fetchedAtUnix: getFetchedAtUnix(result) });
            };
            request.onerror = () => {
                console.error('[IndexedDB] Failed to load freshness for', key, request.error);
                reject(request.error);
            };
        }
    });
}


/**
 * Load multiple fresh market cache entries in one IndexedDB transaction.
 * Missing or stale entries are omitted from the returned array.
 * @param {string[]} keys - Market cache keys in itemId@dataCenter format
 * @param {number} cutoffUnix - Unix timestamp in seconds; entries older than this are stale
 */
async function loadMarketDataBulk(keys, cutoffUnix) {
    const database = await initMarketDatabase();
    const uniqueKeys = Array.from(new Set(keys || []));

    if (uniqueKeys.length === 0) {
        return [];
    }

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readonly');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        const results = [];

        transaction.oncomplete = () => {
            console.log('[IndexedDB] Bulk loaded market data:', results.length, 'of', uniqueKeys.length);
            resolve(results);
        };
        transaction.onerror = () => {
            console.error('[IndexedDB] Failed to bulk load market data:', transaction.error);
            reject(transaction.error);
        };
        transaction.onabort = () => {
            console.error('[IndexedDB] Bulk load transaction aborted:', transaction.error);
            reject(transaction.error);
        };

        for (const key of uniqueKeys) {
            const request = store.get(key);

            request.onsuccess = () => {
                const result = request.result;
                if (!result) {
                    return;
                }

                const unix = getFetchedAtUnix(result);
                if (unix <= cutoffUnix) {
                    return;
                }

                result.fetchedAtUnix = unix;
                results.push(result);
            };
            request.onerror = () => {
                console.error('[IndexedDB] Failed to bulk load market data for', key, request.error);
                reject(request.error);
            };
        }
    });
}

/**
 * Helper to get Unix timestamp from entry (handles both old and new formats)
 */
function getFetchedAtUnix(entry) {
    // New format: Unix timestamp (number)
    if (typeof entry.fetchedAtUnix === 'number') {
        return entry.fetchedAtUnix;
    }
    // Old format: ISO date string
    if (typeof entry.fetchedAt === 'string') {
        try {
            return Math.floor(new Date(entry.fetchedAt).getTime() / 1000);
        } catch (e) {
            console.warn('[IndexedDB] Invalid date format:', entry.fetchedAt);
            return 0;
        }
    }
    return 0;
}

/**
 * Delete stale market data using Unix timestamp cutoff
 * @param {number} cutoffUnix - Unix timestamp in seconds (entries older than this are deleted)
 */
async function deleteStaleMarketData(cutoffUnix) {
    const database = await initMarketDatabase();

    console.log('[IndexedDB] Deleting stale entries through timestamp index up to:', cutoffUnix);

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readwrite');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        const index = store.index('fetchedAtUnix');
        const request = index.openKeyCursor(IDBKeyRange.upperBound(cutoffUnix));
        let deletedCount = 0;
        let settled = false;

        transaction.oncomplete = () => {
            settled = true;
            if (deletedCount > 0) {
                console.log('[IndexedDB] Deleted', deletedCount, 'stale entries');
            }
            resolve(deletedCount);
        };
        transaction.onerror = (event) => {
            if (!settled) reject(transaction.error || event.target?.error);
        };
        transaction.onabort = (event) => {
            if (!settled) reject(transaction.error || event.target?.error);
        };
        request.onerror = () => transaction.abort();
        request.onsuccess = (event) => {
            const cursor = event.target.result;
            if (!cursor) return;
            store.delete(cursor.primaryKey);
            deletedCount++;
            cursor.continue();
        };
    });
}

/**
 * Delete oldest N entries (LRU eviction)
 * @param {number} count - Number of entries to delete
 */
async function deleteOldestEntries(count) {
    const database = await initMarketDatabase();
    const requestedCount = Math.max(0, Math.floor(count || 0));
    if (requestedCount === 0) return 0;

    console.log('[IndexedDB] Deleting', requestedCount, 'oldest indexed entries');

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readwrite');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        const request = store.index('fetchedAtUnix').openKeyCursor();
        let deletedCount = 0;
        let settled = false;

        transaction.oncomplete = () => {
            settled = true;
            console.log('[IndexedDB] Deleted', deletedCount, 'oldest entries');
            resolve(deletedCount);
        };
        transaction.onerror = (event) => {
            if (!settled) reject(transaction.error || event.target?.error);
        };
        transaction.onabort = (event) => {
            if (!settled) reject(transaction.error || event.target?.error);
        };
        request.onerror = () => transaction.abort();
        request.onsuccess = (event) => {
            const cursor = event.target.result;
            if (!cursor || deletedCount >= requestedCount) return;
            store.delete(cursor.primaryKey);
            deletedCount++;
            cursor.continue();
        };
    });
}

/**
 * Delete records that are absent from the timestamp index without reading their payloads.
 * This legacy repair runs only when cache limits are already exceeded.
 */
async function deleteUnindexedMarketData(count) {
    const database = await initMarketDatabase();
    const requestedCount = Math.max(0, Math.floor(count || 0));
    if (requestedCount === 0) return 0;

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readwrite');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        const allKeysRequest = store.getAllKeys();
        const indexedKeysRequest = store.index('fetchedAtUnix').getAllKeys();
        let deletedCount = 0;
        let settled = false;

        transaction.oncomplete = () => {
            settled = true;
            resolve(deletedCount);
        };
        transaction.onerror = (event) => {
            if (!settled) reject(transaction.error || event.target?.error);
        };
        transaction.onabort = (event) => {
            if (!settled) reject(transaction.error || event.target?.error);
        };
        indexedKeysRequest.onsuccess = () => {
            if (allKeysRequest.readyState !== 'done') return;
            const indexedKeys = new Set(indexedKeysRequest.result);
            for (const key of allKeysRequest.result) {
                if (!indexedKeys.has(key) && deletedCount < requestedCount) {
                    store.delete(key);
                    deletedCount++;
                }
            }
        };
        allKeysRequest.onsuccess = () => {
            if (indexedKeysRequest.readyState !== 'done') return;
            const indexedKeys = new Set(indexedKeysRequest.result);
            for (const key of allKeysRequest.result) {
                if (!indexedKeys.has(key) && deletedCount < requestedCount) {
                    store.delete(key);
                    deletedCount++;
                }
            }
        };
    });
}

/**
 * Get market cache statistics using Unix timestamps
 * @param {number} cutoffUnix - Unix timestamp for determining staleness (entries newer than this are valid)
 */
async function getMarketCacheStats(cutoffUnix) {
    const database = await initMarketDatabase();

    return new Promise((resolve, reject) => {
        const transaction = database.transaction([STORE_MARKET_CACHE], 'readonly');
        const store = transaction.objectStore(STORE_MARKET_CACHE);
        const index = store.index('fetchedAtUnix');
        const totalRequest = store.count();
        const indexedRequest = index.count();
        const staleRequest = index.count(IDBKeyRange.upperBound(cutoffUnix));
        const oldestRequest = index.openKeyCursor();
        const newestRequest = index.openKeyCursor(null, 'prev');
        let settled = false;

        transaction.oncomplete = () => {
            settled = true;
            const total = totalRequest.result;
            const indexed = indexedRequest.result;
            const stale = staleRequest.result;
            const legacyUnindexed = Math.max(0, total - indexed);
            const stats = {
                total,
                valid: Math.max(0, indexed - stale),
                stale,
                legacyUnindexed,
                oldestUnix: oldestRequest.result?.key || 0,
                newestUnix: newestRequest.result?.key || 0,
                // A conservative fixed-per-entry policy is stable and bounded. It avoids
                // cloning or serializing listing payloads merely to enforce cache limits.
                sizeBytes: total * APPROXIMATE_MARKET_ENTRY_BYTES
            };
            console.log('[IndexedDB] Cache stats:', stats);
            resolve(stats);
        };
        transaction.onerror = (event) => {
            if (!settled) reject(transaction.error || event.target?.error);
        };
        transaction.onabort = (event) => {
            if (!settled) reject(transaction.error || event.target?.error);
        };
    });
}

async function getSpecializedStorageDiagnostics() {
    const [personal, market, company, databases] = await Promise.all([
        initPersonalDatabase(),
        initMarketDatabase(),
        initCompanyDatabase(),
        indexedDB.databases()
    ]);
    const marker = async database => await loadMigrationMarker(database);
    return {
        databaseNames: {
            personal: PERSONAL_DB_NAME,
            market: MARKET_DB_NAME,
            engine: ENGINE_DB_NAME,
            company: COMPANY_DB_NAME
        },
        versions: {
            personal: personal.version,
            market: market.version,
            engine: ENGINE_DB_VERSION,
            company: company.version
        },
        engineDatabasePresent: databases.some(database => database.name === ENGINE_DB_NAME),
        migrations: {
            personal: await marker(personal),
            market: await marker(market),
            company: await marker(company)
        }
    };
}

// Export functions for Blazor interop
window.IndexedDB = {
    moduleRevision: MODULE_REVISION,
    schemaVersion: DB_VERSION,
    schemaVersions: Object.freeze({
        personal: PERSONAL_DB_VERSION,
        market: MARKET_DB_VERSION,
        engine: ENGINE_DB_VERSION,
        company: COMPANY_DB_VERSION
    }),
    savePlan,
    loadPlan,
    loadAllPlans,
    loadPlanSummaries,
    patchUnlinkedPlanMetadata,
    deletePlansBatch,
    savePlansBatch,
    patchMarketAnalysis,
    patchPlanAndProcurementRoute,
    deletePlan,
    saveSetting,
    loadSetting,
    loadAllSettings,
    saveSettingsBatch,
    loadSettingsWithPrefix,
    deleteSettings,
    saveSettingsWhenSettingsMatchAndRevisionNotNewer,
    clearAllPlans,
    clearMarketCache,
    saveMarketData,
    saveMarketDataBatch,
    mergeAndSaveMarketDataBatch,
    loadMarketData,
    loadMarketDataBulk,
    getMarketDataFreshness,
    deleteStaleMarketData,
    deleteOldestEntries,
    deleteUnindexedMarketData,
    getMarketCacheStats,
    saveTradeCompanyProfile,
    loadTradeCompanyProfiles,
    deleteTradeCompanyProfile,
    saveTradeCrafter,
    saveTradeCraftersBatch,
    loadTradeCrafters,
    deleteTradeCrafter,
    saveTradeOrder,
    saveTradeOrdersBatch,
    applyHostedTradeOrderState,
    applyHostedOwnerVerificationBatch,
    loadHostedOwnerSettings,
    loadTradeOrders,
    loadAllTradeOrders,
    loadTradeOrder,
    deleteTradeOrder,
    saveTradeOrderArchiveSummary,
    loadTradeOrderArchiveSummaries,
    deleteTradeOrderArchiveSummary,
    saveTradeOrderCraftSnapshot,
    loadTradeOrderCraftSnapshot,
    loadTradeOrderCraftSnapshotsForCompany,
    deleteTradeOrderCraftSnapshot,
    loadAllTradeOrderCraftSnapshots,
    deleteTradeOrderCraftSnapshotsForOrder,
    clearTradeOrderCraftSnapshots,
    clearLegacyTradeCommissionStores,
    saveTradePayrollDraft,
    saveTradePayrollDraftsBatch,
    loadTradePayrollDrafts,
    deleteTradePayrollDraft,
    getTradeStoreDiagnostics,
    getSpecializedStorageDiagnostics,
};

console.log(
    `[IndexedDB] Module loaded (revision ${MODULE_REVISION}; ` +
    `personal ${PERSONAL_DB_VERSION}, market ${MARKET_DB_VERSION}, ` +
    `engine ${ENGINE_DB_VERSION}, company ${COMPANY_DB_VERSION})`);
