const journalKey = 'hideOfflineApps.accountMigration.v1';
const legacyKey = 'hideOfflineApps';

interface Migration {
    scope: string;
    account: string;
    id: string;
    value: boolean;
    status: 'pending' | 'complete' | 'abandoned';
}

function readJournal(): Migration | null {
    const raw = localStorage.getItem(journalKey);
    if (raw === null) return null;
    const record: unknown = JSON.parse(raw);
    if (typeof record !== 'object' || record === null ||
        !('scope' in record) || typeof record.scope !== 'string' || !record.scope ||
        !('account' in record) || typeof record.account !== 'string' || !record.account ||
        !('id' in record) || typeof record.id !== 'string' ||
        !/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(record.id) ||
        !('value' in record) || typeof record.value !== 'boolean' ||
        !('status' in record) ||
        (record.status !== 'pending' && record.status !== 'complete' && record.status !== 'abandoned')) {
        throw new Error('The browser preference migration journal is invalid.');
    }
    return { scope: record.scope, account: record.account, id: record.id, value: record.value, status: record.status };
}

function locked<T>(operation: () => T): Promise<T> {
    if (!navigator.locks) {
        return Promise.reject(new Error('Browser preference migration requires cross-tab locking support.'));
    }
    return navigator.locks.request(journalKey, operation);
}

// @spec UX-024
export function abandonForeignPreferenceMigration(account: string): Promise<void> {
    return locked(() => {
        const journal = readJournal();
        if (journal?.status === 'pending' && journal.account !== account) {
            localStorage.setItem(journalKey, JSON.stringify({ ...journal, status: 'abandoned' }));
        }
    });
}

// @spec UX-024
export function claimPreferenceMigration(scope: string, account: string): Promise<Omit<Migration, 'status' | 'account'> | null> {
    return locked(() => {
        let journal = readJournal();
        if (journal?.status === 'complete') {
            localStorage.removeItem(legacyKey);
            return null;
        }
        if (journal?.status === 'abandoned') return null;
        if (journal && (journal.scope !== scope || journal.account !== account)) {
            localStorage.setItem(journalKey, JSON.stringify({ ...journal, status: 'abandoned' }));
            return null;
        }
        if (!journal) {
            const raw = localStorage.getItem(legacyKey);
            if (raw === null) return null;
            let value: unknown;
            try {
                value = JSON.parse(raw);
            } catch {
                throw new Error('The legacy Hide offline apps preference is invalid.');
            }
            if (typeof value !== 'boolean') {
                throw new Error('The legacy Hide offline apps preference is invalid.');
            }
            journal = { scope, account, id: crypto.randomUUID(), value, status: 'pending' };
            localStorage.setItem(journalKey, JSON.stringify(journal));
        }
        return { scope: journal.scope, id: journal.id, value: journal.value };
    });
}

// @spec UX-024
export function completePreferenceMigration(id: string): Promise<void> {
    return locked(() => {
        const journal = readJournal();
        if (!journal || journal.id !== id || journal.status === 'abandoned') {
            throw new Error('The browser migration was abandoned or changed; its legacy value was retained.');
        }
        localStorage.setItem(journalKey, JSON.stringify({ ...journal, status: 'complete' }));
        localStorage.removeItem(legacyKey);
    });
}
