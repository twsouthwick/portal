import assert from 'node:assert/strict';
import { test, beforeEach } from 'node:test';
import { abandonForeignPreferenceMigration, claimPreferenceMigration as claimScoped, completePreferenceMigration } from './preference-migration.ts';

const claimPreferenceMigration = (scope) => claimScoped(scope, `account-${scope}`);

const journalKey = 'hideOfflineApps.accountMigration.v1';
let items;
let failRead;
let failWrite;
let failRemove;
beforeEach(() => {
    items = new Map();
    failRead = failWrite = failRemove = false;
    globalThis.localStorage = {
        getItem(key) { if (failRead) throw Error('Read denied'); return items.get(key) ?? null; },
        setItem(key, value) { if (failWrite) throw Error('Write denied'); items.set(key, value); },
        removeItem(key) { if (failRemove) throw Error('Remove denied'); items.delete(key); }
    };
    let queue = Promise.resolve();
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: {
        locks: { request(_name, callback) {
            const next = queue.then(callback);
            queue = next.catch(() => {});
            return next;
        } }
    } });
});

// @spec UX-024
test('missing, true and false stay distinct; completion is terminal across accounts', async () => {
    assert.equal(await claimPreferenceMigration('a'), null);
    assert.equal(items.has(journalKey), false);
    for (const value of [true, false]) {
        items.clear();
        items.set('hideOfflineApps', JSON.stringify(value));
        const pending = await claimPreferenceMigration('a');
        assert.equal(pending.value, value);
        assert.equal((await claimPreferenceMigration('a')).id, pending.id);
        await completePreferenceMigration(pending.id);
        assert.equal(items.has('hideOfflineApps'), false);
        items.set('hideOfflineApps', 'true');
        assert.equal(await claimPreferenceMigration('b'), null);
    }
});

// @spec UX-024
test('invalid legacy data, invalid journal, read/write failures never count as completion', async () => {
    for (const raw of ['broken', 'null', '0', '"true"', '{}', '']) {
        items.set('hideOfflineApps', raw);
        await assert.rejects(claimPreferenceMigration('a'));
        assert.equal(items.has(journalKey), false);
    }
    items.set('hideOfflineApps', 'true');
    failRead = true;
    await assert.rejects(claimPreferenceMigration('a'), /Read denied/);
    failRead = false;
    failWrite = true;
    await assert.rejects(claimPreferenceMigration('a'), /Write denied/);
    assert.equal(items.has(journalKey), false);
    failWrite = false;
    items.set(journalKey, '{"status":"complete"}');
    await assert.rejects(claimPreferenceMigration('a'), /journal/i);
    assert.equal(items.get('hideOfflineApps'), 'true');
    items.delete(journalKey);
    const pending = await claimPreferenceMigration('a');
    items.set(journalKey, JSON.stringify({ ...pending, status: ['complete'] }));
    await assert.rejects(claimPreferenceMigration('a'), /journal/i);
    assert.equal(items.get('hideOfflineApps'), 'true');
});

// @spec UX-024
test('cross-tab claims share an ID; another scope abandons without importing or removing', async () => {
    items.set('hideOfflineApps', 'false');
    const [one, two] = await Promise.all([claimPreferenceMigration('a'), claimPreferenceMigration('a')]);
    assert.equal(one.id, two.id);
    assert.equal(await claimPreferenceMigration('b'), null);
    assert.equal(await claimPreferenceMigration('a'), null);
    assert.equal(items.get('hideOfflineApps'), 'false');
    await assert.rejects(completePreferenceMigration(one.id), /abandoned/i);
});

// @spec UX-024
test('completion write precedes removal and cleanup is repeatable after failure', async () => {
    items.set('hideOfflineApps', 'true');
    const pending = await claimPreferenceMigration('a');
    failWrite = true;
    await assert.rejects(completePreferenceMigration(pending.id));
    assert.equal(items.get('hideOfflineApps'), 'true');
    assert.equal(JSON.parse(items.get(journalKey)).status, 'pending');
    failWrite = false;
    failRemove = true;
    await assert.rejects(completePreferenceMigration(pending.id));
    assert.equal(JSON.parse(items.get(journalKey)).status, 'complete');
    failRemove = false;
    assert.equal(await claimPreferenceMigration('a'), null);
    assert.equal(items.has('hideOfflineApps'), false);
});

// @spec UX-024
test('no cross-tab locking capability fails explicitly without touching storage', async () => {
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: {} });
    items.set('hideOfflineApps', 'true');
    await assert.rejects(claimPreferenceMigration('a'), /locking/i);
    assert.equal(items.has(journalKey), false);
});

// @spec UX-024
test('an account change abandons a pending journal before any profile load', async () => {
    items.set('hideOfflineApps', 'true');
    const pending = await claimScoped('alice-instance', 'alice');
    await abandonForeignPreferenceMigration('alice');
    assert.equal(JSON.parse(items.get(journalKey)).status, 'pending');
    await abandonForeignPreferenceMigration('bob');
    assert.equal(JSON.parse(items.get(journalKey)).status, 'abandoned');
    assert.equal(await claimScoped('alice-instance', 'alice'), null);
    assert.equal(items.get('hideOfflineApps'), 'true');
    await assert.rejects(completePreferenceMigration(pending.id), /abandoned/i);
    const { account: _, ...withoutAccount } = { ...pending, status: 'pending' };
    items.set(journalKey, JSON.stringify(withoutAccount));
    await assert.rejects(claimScoped('alice-instance', 'alice'), /journal/i);
});
