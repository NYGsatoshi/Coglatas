import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { chmodSync, linkSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { join, resolve, sep } from 'node:path';
import { tmpdir } from 'node:os';
import { test } from 'node:test';
import { createHash, randomBytes } from 'node:crypto';
import { Actor } from '../../scripts/ci/synthetic-logical-recovery-probe.mjs';
import { fileURLToPath } from 'node:url';
import { assertDisjoint, assertSameSnapshot, assertTruncatedArchiveFailure, awaitOutboxIdle, beneath, corruptCopy, disableSourceSeed,
  hostedContract, resourceNames, restoreArchive, restoreCheckpointArchives, restoreDatabaseOnce, snapshotEquality, validateComposition, validateTar } from '../../scripts/ci/run-synthetic-logical-recovery.mjs';
import { prepareRecoveryWorkflow, validateRecoveryReceipt, validateRecoveryReceiptData, writeRecoveryReceipt } from '../../scripts/ci/synthetic-logical-recovery-receipt.mjs';

const root = fileURLToPath(new URL('../..', import.meta.url));
const image = 'sha256:' + 'a'.repeat(64), project = 'coglatas-recovery-123-1-0123456789ab-target';
const validHost = () => ({ GITHUB_ACTIONS: 'true', GITHUB_REPOSITORY: 'Coglatate/Coglatas',
  GITHUB_REPOSITORY_ID: '1261244608', GITHUB_ACTOR: 'synthetic-maintainer-login', GITHUB_ACTOR_ID: '285141121', GITHUB_EVENT_NAME: 'workflow_dispatch',
  COGLATAS_LOGICAL_RECOVERY_SELECTED: '1', GITHUB_RUN_ATTEMPT: '1', GITHUB_RUN_ID: '123', GITHUB_SHA: 'b'.repeat(40),
  GITHUB_WORKFLOW_REF: 'Coglatate/Coglatas/.github/workflows/licensed-real-backend-acceptance.yml@refs/heads/test/recovery' });
const configuration = () => ({
  services: { app: { image, environment: {
    ASPNETCORE_ENVIRONMENT: 'Test', Tenancy__AppMode: 'SaaS', Tenancy__TenantResolutionStrategy: 'HeaderForDevelopmentOnly',
    Tenancy__AllowDevelopmentHeaderTenantResolution: 'true', Security__EnableCsrfProtection: 'true',
    Tenancy__SeedOnStartup: 'false', UiShell__SeedOnStartup: 'false', COGLATAS_SEED_ADMIN_ENABLED: 'false',
    COGLATAS_BROWSER_SMOKE_SEED_ENABLED: 'false', COGLATAS_DEMO_DATASET_ENABLED: 'false',
    SecurityCiFixture__Enabled: 'false', LocalAdmin__SeedOnStartup: 'false',
  }, volumes: [{ type: 'volume', source: 'uploads', target: '/app/storage/uploads' },
    { type: 'volume', source: 'protection_keys', target: '/app/data/protection-keys' }] },
  postgres: { image: 'sha256:' + 'c'.repeat(64), volumes: [{ type: 'volume', source: 'pgdata', target: '/var/lib/postgresql' }] } },
  networks: { default: { name: project + '_default', internal: true } },
  volumes: Object.fromEntries(['pgdata', 'uploads', 'protection_keys'].map(key => [key, { name: project + '_' + key }])),
});
const options = { target: true, image, project };

await test('disabling the source fixture removes its active credential without a reusable replacement', () => {
  const original = randomBytes(32).toString('base64url');
  const env = { COGLATAS_RECOVERY_SOURCE_SEED: 'true', COGLATAS_RECOVERY_FIXTURE_PASSWORD: original, other: 'unchanged' };
  disableSourceSeed(env);
  const replacement = env.COGLATAS_RECOVERY_FIXTURE_PASSWORD;
  assert.equal(env.COGLATAS_RECOVERY_SOURCE_SEED, 'false');
  assert.equal(env.other, 'unchanged');
  assert.match(replacement, /^[A-Za-z0-9_-]{43}$/);
  assert.notEqual(replacement, original);
  disableSourceSeed(env);
  assert.notEqual(env.COGLATAS_RECOVERY_FIXTURE_PASSWORD, replacement);
});

await test('the exact service allowlist is independent of insertion order', () => {
  const config = configuration();
  config.services = Object.fromEntries(Object.entries(config.services).reverse());
  assert.equal(validateComposition(config, options), true);
  config.services.unapproved = {};
  assert.throws(() => validateComposition(config, options), { code: 'TARGET_SERVICES' });
});

await test('checkpoint diagnostics expose only fixed component equality without weakening strict rejection', () => {
  const privateValue = 'SYNTHETIC_PRIVATE_SNAPSHOT_VALUE';
  const source = { schema: privateValue, rows: [[privateValue]], sequences: [], uploads: [], keys: [],
    catalog: Object.fromEntries(['relations', 'constraints', 'indexes', 'triggers', 'functions', 'policies',
      'schemas', 'defaults', 'roles', 'memberships', 'migrations'].map(key => [key, [privateValue]])) };
  const target = structuredClone(source); target.catalog.triggers = ['different'];
  const result = snapshotEquality(source, target);
  assert.deepEqual(result.components, { schema: true, rows: true, catalog: false, sequences: true, uploads: true, keys: true });
  assert.equal(result.catalog.triggers, false);
  assert.equal(Object.values(result.catalog).filter(value => value === true).length, 10);
  assert.equal(JSON.stringify(result).includes(privateValue), false);
  assert.ok(Object.values(snapshotEquality({}, {}).components).every(value => value === false));
  assert.throws(() => assertSameSnapshot(source, target), { code: 'STRICT_SNAPSHOT' });
});

await test('actual upload and key extraction forwards the original archive buffers without a TTY', () => {
  const labels = ['--label', 'com.docker.compose.project=' + project,
    '--label', 'com.docker.compose.service=mechanism-helper'];
  const volumes = [project + '_uploads', project + '_protection_keys'];
  const archives = [tar('./upload.txt'), tar('./key.xml')];
  const calls = [], result = { status: 0 };
  const docker = (args, options) => { calls.push({ args, options }); return result; };
  for (let index = 0; index < volumes.length; index++)
    assert.equal(restoreArchive(docker, labels, volumes[index], archives[index]), result);
  assert.equal(calls.length, 2);
  for (let index = 0; index < calls.length; index++) {
    assert.deepEqual(calls[index].args, ['run', '--rm', '--interactive', ...labels, '--network', 'none', '--read-only',
      '--mount', `type=volume,source=${volumes[index]},target=/restore`, '--entrypoint', '/bin/tar',
      'node@sha256:e7add2a490bb17d97b485b8641bd88455fff7839ade0f5eba493c3508124d413',
      '-xpf', '-', '-C', '/restore']);
    assert.deepEqual(Object.keys(calls[index].options), ['input']);
    assert.equal(calls[index].options.input, archives[index]);
  }
});

await test('archive extraction preserves the first command failure without retry or replacement', () => {
  const failure = new Error('Synthetic extraction failure'); let calls = 0;
  const docker = () => { calls++; throw failure; };
  assert.throws(() => restoreArchive(docker, [], project + '_uploads', tar('./upload.txt')),
    error => error === failure);
  assert.equal(calls, 1);
});

await test('actual checkpoint archives restore original upload then key bytes with their closed stages', () => {
  const uploads = Buffer.from('Original synthetic uploads'), keys = Buffer.from('Original synthetic keys');
  const labels = ['--label', 'com.docker.compose.project=owned-source'];
  const volumes = ['owned-target-uploads', 'owned-target-keys'], stages = [], calls = [];
  const docker = (args, options) => { calls.push({ args, input: options.input, stage: stages.at(-1) }); };
  restoreCheckpointArchives(docker, labels, volumes, [uploads, keys], stage => { stages.push(stage); });
  assert.deepEqual(stages, ['restore-uploads', 'restore-keys']);
  assert.equal(calls.length, 2);
  calls.forEach((call, index) => {
    assert.equal(call.input, [uploads, keys][index]);
    assert.ok(call.args.includes(`type=volume,source=${volumes[index]},target=/restore`));
    assert.ok(call.args.includes('--interactive'));
    assert.deepEqual(call.args.slice(-4), ['-xpf', '-', '-C', '/restore']);
    assert.equal(call.stage, stages[index]);
  });
});

await test('an upload archive failure preserves the original error and never attempts the key archive', () => {
  const failure = new Error('Original upload extraction failure'), calls = [], stages = [];
  const uploads = Buffer.from('Original synthetic uploads'), keys = Buffer.from('Original synthetic keys');
  const docker = (args, options) => { calls.push({ args, input: options.input }); throw failure; };
  assert.throws(() => restoreCheckpointArchives(docker, [], ['uploads', 'keys'], [uploads, keys], stage => { stages.push(stage); }),
    error => error === failure);
  assert.equal(calls.length, 1); assert.equal(calls[0].input, uploads);
  assert.deepEqual(stages, ['restore-uploads']);
});

await test('a key archive failure preserves both original commands and never retries either archive', () => {
  const failure = new Error('Original key extraction failure'), calls = [], stages = [];
  const uploads = Buffer.from('Original synthetic uploads'), keys = Buffer.from('Original synthetic keys');
  const docker = (args, options) => {
    calls.push({ args, input: options.input });
    if (calls.length === 2) throw failure;
  };
  assert.throws(() => restoreCheckpointArchives(docker, [], ['uploads', 'keys'], [uploads, keys], stage => { stages.push(stage); }),
    error => error === failure);
  assert.equal(calls.length, 2); assert.equal(calls[0].input, uploads); assert.equal(calls[1].input, keys);
  assert.deepEqual(stages, ['restore-uploads', 'restore-keys']);
});

const restoreContext = (result = { status: 0 }) => {
  const calls = [], probes = [], names = { target: 'owned-target', fault: 'owned-fault' };
  const receipt = { restoreCalls: { target: 0, fault: 0 }, corruptArchiveRejectedByPgRestore: false };
  const context = { calls, probes, names, receipt,
    compose(project, args, options) {
      calls.push({ project, args, options, countsAtCall: { ...receipt.restoreCalls } });
      if (args[3] === '/bin/sh') return { status: 0,
        stdout: Buffer.from(createHash('sha256').update(options.input).digest('hex') + '  /tmp/coglatas-recovery.list\n') };
      return result;
    },
    psql(project, sql) { probes.push({ project, sql }); return '1'; },
  };
  return context;
};
const restoreList = Buffer.from('1; 2606 12 FK CONSTRAINT public child parent_fk postgres\n');
const restoreDump = Buffer.concat([Buffer.from('PGDMP'), Buffer.alloc(1024, 7)]);

await test('actual database restore installs the original list before exactly one native target command', () => {
  const context = restoreContext();
  restoreDatabaseOnce(context, context.names.target, restoreDump, false, restoreList);
  assert.equal(context.calls.length, 2);
  assert.equal(context.calls[0].args[3], '/bin/sh');
  assert.equal(context.calls[0].options.input, restoreList);
  assert.deepEqual(context.calls[0].countsAtCall, { target: 0, fault: 0 });
  assert.deepEqual(context.calls[1].args, ['exec', '-T', 'postgres', '/usr/local/bin/pg_restore', '-U', 'coglatas_smoke', '-d', 'coglatas_smoke',
    '--no-owner', '--no-privileges', '--exit-on-error', '--use-list=/tmp/coglatas-recovery.list']);
  assert.deepEqual(context.calls[1].options, { input: restoreDump, allowFailure: false });
  assert.equal(context.calls[1].project, context.names.target);
  assert.deepEqual(context.calls[1].countsAtCall, { target: 1, fault: 0 });
  assert.deepEqual(context.receipt.restoreCalls, { target: 1, fault: 0 });
  assert.deepEqual(context.probes, []); assert.equal(context.receipt.corruptArchiveRejectedByPgRestore, false);
});

await test('actual fault restore requires native EOF rejection followed by a ready fault database', () => {
  const context = restoreContext({ status: 1, stderr: Buffer.from('pg_restore: error: could not read from input file: end of file\n') });
  const corrupt = corruptCopy(restoreDump);
  restoreDatabaseOnce(context, context.names.fault, corrupt, true, restoreList);
  assert.equal(context.calls.length, 2);
  assert.deepEqual(context.calls[1].options, { input: corrupt, allowFailure: true });
  assert.equal(context.calls[1].project, context.names.fault);
  assert.deepEqual(context.receipt.restoreCalls, { target: 0, fault: 1 });
  assert.deepEqual(context.probes, [{ project: context.names.fault, sql: 'SELECT 1;' }]);
  assert.equal(context.receipt.corruptArchiveRejectedByPgRestore, true);
});

await test('a repeated target or fault restore performs no helper, native command or counter increment', () => {
  for (const kind of ['target', 'fault']) {
    const context = restoreContext(); context.receipt.restoreCalls[kind] = 1;
    assert.throws(() => restoreDatabaseOnce(context, context.names[kind], restoreDump, kind === 'fault', restoreList), { code: 'RESTORE_RETRY' });
    assert.deepEqual(context.calls, []); assert.deepEqual(context.probes, []);
    assert.equal(context.receipt.restoreCalls[kind], 1);
  }
});

await test('unrelated client failures cannot qualify the actual fault restore or trigger a readiness probe', () => {
  for (const result of [{ status: 125, stderr: Buffer.from('Docker unavailable\n') },
    { status: 1, stderr: Buffer.from('pg_restore: error: connection to server failed\n') },
    { status: 0, stderr: Buffer.alloc(0) }]) {
    const context = restoreContext(result);
    assert.throws(() => restoreDatabaseOnce(context, context.names.fault, restoreDump, true, restoreList), { code: 'FAULT_NOT_ARCHIVE_REJECTION' });
    assert.equal(context.calls.length, 2); assert.deepEqual(context.probes, []);
    assert.deepEqual(context.receipt.restoreCalls, { target: 0, fault: 1 });
    assert.equal(context.receipt.corruptArchiveRejectedByPgRestore, false);
  }
});

await test('a dead fault database keeps native archive rejection unqualified', () => {
  const context = restoreContext({ status: 1, stderr: Buffer.from('pg_restore: error: could not read from input file: end of file\n') });
  context.psql = (project, sql) => { context.probes.push({ project, sql }); return '0'; };
  assert.throws(() => restoreDatabaseOnce(context, context.names.fault, restoreDump, true, restoreList), { code: 'FAULT_DB_UNAVAILABLE' });
  assert.equal(context.calls.length, 2); assert.equal(context.probes.length, 1);
  assert.equal(context.receipt.corruptArchiveRejectedByPgRestore, false);
});

await test('the original fault readiness command error escapes unchanged without retry or success credit', () => {
  const context = restoreContext({ status: 1, stderr: Buffer.from('pg_restore: error: could not read from input file: end of file\n') });
  const failure = new Error('Original readiness command failure');
  context.psql = (project, sql) => { context.probes.push({ project, sql }); throw failure; };
  assert.throws(() => restoreDatabaseOnce(context, context.names.fault, restoreDump, true, restoreList), error => error === failure);
  assert.equal(context.calls.length, 2); assert.equal(context.probes.length, 1);
  assert.equal(context.receipt.restoreCalls.fault, 1);
  assert.equal(context.receipt.corruptArchiveRejectedByPgRestore, false);
});

await test('the original native command error escapes by identity once and cannot be retried', () => {
  const context = restoreContext(), original = context.compose, failure = new Error('Original native command failure');
  context.compose = (...args) => {
    const result = original(...args);
    if (args[1][3] === '/usr/local/bin/pg_restore') throw failure;
    return result;
  };
  assert.throws(() => restoreDatabaseOnce(context, context.names.target, restoreDump, false, restoreList), error => error === failure);
  assert.equal(context.calls.length, 2); assert.deepEqual(context.receipt.restoreCalls, { target: 1, fault: 0 });
  assert.throws(() => restoreDatabaseOnce(context, context.names.target, restoreDump, false, restoreList), { code: 'RESTORE_RETRY' });
  assert.equal(context.calls.length, 2); assert.deepEqual(context.probes, []);
});

await test('installation failure leaves zero restore calls and preserves its original command error', () => {
  const context = restoreContext(), failure = new Error('Original list installation failure');
  let calls = 0;
  context.compose = () => { calls++; throw failure; };
  assert.throws(() => restoreDatabaseOnce(context, context.names.target, restoreDump, false, restoreList), error => error === failure);
  assert.equal(calls, 1); assert.deepEqual(context.receipt.restoreCalls, { target: 0, fault: 0 });
  assert.deepEqual(context.probes, []); assert.equal(context.receipt.corruptArchiveRejectedByPgRestore, false);
});

await test('a nonzero ordinary target outcome is rejected without qualifying the fault oracle', () => {
  const context = restoreContext({ status: 1 });
  assert.throws(() => restoreDatabaseOnce(context, context.names.target, restoreDump, false, restoreList), { code: 'RESTORE_OUTCOME' });
  assert.equal(context.calls.length, 2); assert.deepEqual(context.probes, []);
  assert.equal(context.receipt.corruptArchiveRejectedByPgRestore, false);
});

await test('only native pg_restore truncated-input rejection qualifies the fault injection', () => {
  const native = { status: 1, stderr: Buffer.from('pg_restore: error: could not read from input file: end of file\n') };
  assert.doesNotThrow(() => assertTruncatedArchiveFailure(native));
  for (const result of [
    { ...native, status: 0 }, { ...native, status: 125 }, { ...native, status: 127 },
    { ...native, status: null, signal: 'SIGTERM' }, { ...native, error: new Error('exec unavailable') },
    { ...native, stderr: Buffer.from('Error response from daemon: container not running\n') },
    { ...native, stderr: Buffer.from('pg_restore: error: connection to server failed\n') },
    { ...native, stderr: Buffer.alloc(0) }, { ...native, stderr: native.stderr.toString() },
  ]) assert.throws(() => assertTruncatedArchiveFailure(result), { code: 'FAULT_NOT_ARCHIVE_REJECTION' });
});

await test('strict snapshots preserve adjacent bigint sequence values and reject lossy numeric input', () => {
  const source = JSON.parse('{"sequences":[["public","original",["bigint","1","1","9223372036854775807","1","1",false],"9007199254740992",true]]}');
  const changed = structuredClone(source);
  changed.sequences[0][3] = '9007199254740993';
  assert.doesNotThrow(() => assertSameSnapshot(source, structuredClone(source)));
  assert.throws(() => assertSameSnapshot(source, changed), { code: 'STRICT_SNAPSHOT' });
  const lossy = JSON.parse('{"sequences":[9007199254740993]}');
  assert.throws(() => assertSameSnapshot(lossy, lossy), { code: 'SNAPSHOT_NUMBER_PRECISION' });
});

await test('only the exact first-attempt owner-dispatched Linux workflow is admitted', () => {
  assert.deepEqual(hostedContract(validHost(), 'linux', []), { runId: '123', attempt: 1, sourceSha: 'b'.repeat(40) });
  for (const mutation of [{ GITHUB_ACTIONS: 'false' }, { GITHUB_REPOSITORY_ID: '0' }, { GITHUB_ACTOR_ID: '999' }, { GITHUB_ACTOR_ID: '999', GITHUB_ACTOR: 'another-user' },
    { GITHUB_REPOSITORY: 'other/Coglatas' }, { GITHUB_ACTOR_ID: '999', GITHUB_ACTOR: 'another-user', GITHUB_REPOSITORY_OWNER: 'another-user' },
    { GITHUB_EVENT_NAME: 'pull_request' }, { GITHUB_RUN_ATTEMPT: '2' }, { COGLATAS_LOGICAL_RECOVERY_SELECTED: '0' },
    { GITHUB_WORKFLOW_REF: 'other/repo/.github/workflows/licensed-real-backend-acceptance.yml@refs/heads/main' }])
    assert.throws(() => hostedContract({ ...validHost(), ...mutation }, 'linux', []), { code: 'HOST_CONTRACT' });
  assert.throws(() => hostedContract(validHost(), 'win32', []), { code: 'HOST_CONTRACT' });
  assert.throws(() => hostedContract(validHost(), 'linux', ['--host=example.test']), { code: 'HOST_CONTRACT' });
});

await test('remote Docker endpoints, contexts and TLS credentials are rejected before commands', () => {
  for (const mutation of [{ DOCKER_HOST: 'ssh://example.test' }, { DOCKER_HOST: 'tcp://127.0.0.1:2375' },
    { DOCKER_CONTEXT: 'production' }, { DOCKER_TLS_VERIFY: '1' }, { DOCKER_CERT_PATH: '/private/keys' }])
    assert.throws(() => hostedContract({ ...validHost(), ...mutation }, 'linux', []), { code: 'LOCAL_DOCKER' });
  hostedContract({ ...validHost(), DOCKER_HOST: 'unix:///var/run/docker.sock', DOCKER_CONTEXT: 'default' }, 'linux', []);
});

await test('default-off CLI produces only a closed error without attempting recovery', () => {
  const secret = 'SYNTHETIC_PRIVATE_VALUE_MUST_NOT_APPEAR';
  const result = spawnSync(process.execPath, [resolve(root, 'scripts/ci/run-synthetic-logical-recovery.mjs')], {
    encoding: 'utf8', env: { GITHUB_ACTIONS: 'false', SYNCFUSION_LICENSE: secret, DOCKER_HOST: 'ssh://' + secret },
  });
  assert.equal(result.status, 1); assert.equal(result.stdout, '');
  assert.equal(result.stderr, 'Synthetic logical recovery rejected before qualification.\n');
  assert.ok(!result.stderr.includes(secret));
});

await test('source, target and fault names are unique closed per-run identities', () => {
  const names = resourceNames('123', '0123456789ab');
  assert.equal(new Set(Object.values(names)).size, 3);
  assert.ok(Object.values(names).every(name => name.startsWith('coglatas-recovery-123-1-0123456789ab-')));
  for (const run of ['../deploy', '0', '001', '123\n']) assert.throws(() => resourceNames(run, '0123456789ab'));
  assert.throws(() => resourceNames('123', 'caller-selected-project'));
});

await test('private output paths cannot escape their explicitly owned root', () => {
  const folder = resolve(root, 'artifacts', 'synthetic-example');
  assert.equal(beneath(folder, resolve(folder, 'database.dump')), resolve(folder, 'database.dump'));
  assert.throws(() => beneath(folder, folder), { code: 'PRIVATE_PATH' });
  assert.throws(() => beneath(folder, resolve(folder, '..', 'outside')), { code: 'PRIVATE_PATH' });
});

await test('a restore target contains only the same-image app and PostgreSQL with volume mounts', () => {
  assert.equal(validateComposition(configuration(), options), true);
  for (const mutate of [config => { config.services.migrate = {}; }, config => { config.services.app.build = {}; },
    config => { config.services.app.image = 'some-floating-tag'; },
    config => { config.services.app.volumes[0] = { type: 'bind', source: '/srv/deploy', target: '/app/storage/uploads' }; }]) {
    const config = configuration(); mutate(config); assert.throws(() => validateComposition(config, options));
  }
});

await test('production mode and every restored seed/bootstrap path are rejected', () => {
  for (const [key, value] of [['ASPNETCORE_ENVIRONMENT', 'Production'], ['Tenancy__AppMode', 'OnPremSingleTenant'],
    ['SecurityCiFixture__Enabled', 'true'], ['LocalAdmin__SeedOnStartup', 'true'], ['COGLATAS_SEED_ADMIN_ENABLED', 'true'],
    ['COGLATAS_BROWSER_SMOKE_SEED_ENABLED', 'true'], ['COGLATAS_DEMO_DATASET_ENABLED', 'true'],
    ['Tenancy__SeedOnStartup', 'true'], ['UiShell__SeedOnStartup', 'true'], ['BootstrapAdmin__Email', 'synthetic@example.test']]) {
    const config = configuration(); config.services.app.environment[key] = value;
    assert.throws(() => validateComposition(config, options), key);
  }
});

await test('source configuration admits only its three executing services and the repository build', () => {
  const config = configuration();
  config.services.app.build = { context: resolve(root), dockerfile: 'Dockerfile' };
  config.services.migrate = { image };
  const sourceOptions = { ...options, target: false };
  assert.equal(validateComposition(config, sourceOptions), true);
  for (const mutate of [value => { value.services.browser = { network_mode: 'host' }; },
    value => { value.services.app.build.context = resolve(root, '..'); },
    value => { value.services.migrate.privileged = true; },
    value => { value.services.app.environment.SecurityCiFixture__Enabled = 'unexpected'; }]) {
    const actual = structuredClone(config); mutate(actual);
    assert.throws(() => validateComposition(actual, sourceOptions));
  }
});

await test('public ports, host/shared namespaces, external volumes and routed networks are rejected', () => {
  for (const mutate of [config => { config.services.app.ports = [{ target: 8080, published: '8080', host_ip: '0.0.0.0' }]; },
    config => { config.services.app.network_mode = 'host'; }, config => { config.services.app.pid = 'host'; },
    config => { config.services.postgres.privileged = true; }, config => { config.volumes.pgdata.external = true; },
    config => { config.volumes.pgdata.name = 'deploy_pgdata'; }, config => { config.volumes.pgdata.driver_opts = { device: '/srv/live' }; },
    config => { config.networks.default.internal = false; }, config => { config.networks.default.name = 'deploy_default'; },
    config => { config.networks.default.driver_opts = { 'com.docker.network.bridge.gateway_mode_ipv4': 'routed' }; }]) {
    const config = configuration(); mutate(config); assert.throws(() => validateComposition(config, options));
  }
});

await test('source and target cannot alias a database, upload or key volume', () => {
  assertDisjoint(['source-files', 'source-keys', 'source-db'], ['target-files', 'target-keys', 'target-db']);
  for (const target of [['target-files', 'source-keys', 'target-db'], ['target-files', 'target-files', 'target-db'], []])
    assert.throws(() => assertDisjoint(['source-files', 'source-keys', 'source-db'], target), { code: 'VOLUME_ALIAS' });
});

await test('Outbox drain is a bounded readiness observation and never changes its rows', async () => {
  const samples = ['2', '1', '0']; let reads = 0, pauses = 0;
  await awaitOutboxIdle(() => { reads++; return samples.shift(); }, async () => { pauses++; });
  assert.equal(reads, 3); assert.equal(pauses, 2);
  reads = 0;
  await assert.rejects(awaitOutboxIdle(() => { reads++; return '1'; }, async () => {}), { code: 'OUTBOX_NOT_IDLE' });
  assert.equal(reads, 30);
  await assert.rejects(awaitOutboxIdle(() => 'unknown', async () => {}), { code: 'OUTBOX_SCHEMA' });
});

await test('row/schema/catalog/migration/key/file/sequence changes cannot pass equal counts', () => {
  const checkpoint = { schema: 'raw-schema', rows: [['public', 'audit_logs', 1, 'original-row']],
    catalog: { constraints: ['original-check'], migrations: ['migration-1', 'migration-2'] },
    uploads: [['file', 3, 'original-file']], keys: [['key', 'original-key']], sequences: [['sequence', 1, false]] };
  assertSameSnapshot(checkpoint, structuredClone(checkpoint));
  for (const mutate of [data => { data.schema = 'different-schema'; }, data => { data.rows[0][3] = 'altered-row'; },
    data => { data.catalog.constraints[0] = 'weakened-check'; }, data => { data.catalog.migrations.reverse(); },
    data => { data.uploads[0][2] = 'altered-file'; }, data => { data.keys[0][1] = 'different-key'; },
    data => { data.sequences[0][2] = true; }]) {
    const actual = structuredClone(checkpoint); mutate(actual);
    assert.throws(() => assertSameSnapshot(checkpoint, actual), { code: 'STRICT_SNAPSHOT' });
  }
});

await test('failure injection creates a distinct truncated copy and leaves the original untouched', () => {
  const original = Buffer.concat([Buffer.from('PGDMP'), Buffer.alloc(1024, 7)]), before = Buffer.from(original);
  const corrupt = corruptCopy(original);
  assert.equal(corrupt.length, 128); assert.deepEqual(original, before);
  corrupt[0] = 0; assert.deepEqual(original, before);
  assert.throws(() => corruptCopy(Buffer.alloc(1024)), { code: 'DUMP_FORMAT' });
});

function tar(name, type = '0', content = Buffer.from('synthetic')) {
  const header = Buffer.alloc(512);
  header.write(name); header.write('0000600\0', 100); header.write('0000000\0', 108); header.write('0000000\0', 116);
  header.write(content.length.toString(8).padStart(11, '0') + '\0', 124);
  header.write('00000000000\0', 136); header.fill(32, 148, 156); header.write(type, 156);
  const sum = [...header].reduce((a, b) => a + b, 0);
  header.write(sum.toString(8).padStart(6, '0') + '\0 ', 148);
  return Buffer.concat([header, content, Buffer.alloc((512 - content.length % 512) % 512), Buffer.alloc(1024)]);
}

await test('tar validation admits regular original bytes but rejects traversal, links, devices and corruption', () => {
  assert.deepEqual(validateTar(tar('./file.txt')), { files: 1, expanded: 9 });
  for (const name of ['../outside', '/outside', './directory/../../outside', 'directory\\outside'])
    assert.throws(() => validateTar(tar(name)), { code: 'TAR_PATH' });
  for (const type of ['1', '2', '3', '4', '6', 'L', 'x']) assert.throws(() => validateTar(tar('./file', type)));
  const invalid = tar('./file'); invalid[1] ^= 1; assert.throws(() => validateTar(invalid));
  assert.throws(() => validateTar(tar('./file').subarray(0, 512)));
});

await test('private raw material cannot enter the explicit workflow upload boundary', () => {
  const workflow = readFileSync(resolve(root, '.github/workflows/licensed-real-backend-acceptance.yml'), 'utf8');
  assert.ok(!workflow.includes('artifacts/synthetic-logical-recovery/*/receipt.json'));
  const upload = workflow.slice(workflow.indexOf('- name: Upload closed synthetic logical recovery receipt'),
    workflow.indexOf('- name: Run canonical FCI-04'));
  assert.ok(upload.includes('retention-days: 7'));
  assert.ok(upload.includes('steps.logical_recovery_admission.outputs.admitted'));
  assert.ok(upload.includes('path: ${{ steps.logical_recovery_receipt.outputs.receipt_path }}'));
  for (const forbidden of ['database.dump', 'uploads.tar', 'keys.tar', 'RUNNER_TEMP', 'probe-checkpoint.json',
    'catalog.raw.json', 'triggers.raw.json', 'restore-original.list', 'restore-planned.list'])
    assert.ok(!upload.includes(forbidden));
});

function receiptFixture(t) {
  const temporary = realpathSync(mkdtempSync(join(realpathSync(tmpdir()), 'coglatas-recovery-receipt-test-')));
  const source = join(temporary, 'source'); mkdirSync(source, { mode: 0o700 });
  writeFileSync(join(source, '.gitignore'), 'artifacts/\n');
  writeFileSync(join(source, 'source.txt'), 'Owned synthetic receipt protocol source.\n');
  const git = args => execFileSync('/usr/bin/git', args, { cwd: source, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  git(['init', '--quiet']); git(['add', '.']);
  git(['-c', 'commit.gpgsign=false', '-c', 'user.name=Synthetic Receipt Fixture',
    '-c', 'user.email=synthetic-receipt@example.test', 'commit', '--quiet', '-m', 'Prepare owned synthetic source']);
  const output = join(temporary, 'command-output'); writeFileSync(output, '', { mode: 0o600 });
  const env = { ...validHost(), GITHUB_WORKSPACE: source, GITHUB_SHA: git(['rev-parse', 'HEAD']),
    GITHUB_JOB: 'licensed-real-backend', GITHUB_OUTPUT: output,
    COGLATAS_RECOVERY_REUSE_MAIN_ARTIFACTS: 'false', COGLATAS_RECOVERY_SOURCE_TREE: git(['rev-parse', 'HEAD^{tree}']) };
  t.after(() => {
    assert.ok(temporary.startsWith(realpathSync(tmpdir()) + sep));
    assert.ok(temporary.slice(realpathSync(tmpdir()).length + 1).startsWith('coglatas-recovery-receipt-test-'));
    rmSync(temporary, { recursive: true, force: true });
  });
  return { root: source, env, git, output, identity: hostedContract(env, 'linux', []),
    outputText: () => readFileSync(output, 'utf8'), resetOutput: () => writeFileSync(output, '') };
}

function closedReceipt(fixture, status = 'ERROR') {
  const receipt = { schemaVersion: 1, kind: 'SYNTHETIC_LOGICAL_RECOVERY_MECHANISM', ...fixture.identity,
    receiptNonce: '0123456789ab', admittedSourceTree: fixture.env.COGLATAS_RECOVERY_SOURCE_TREE,
    githubJob: fixture.env.GITHUB_JOB, jobIdReconciliation: 'REQUIRES_PROVIDER_METADATA', trustedAttestation: 'UNVERIFIED',
    status, testedCombinedTree: status === 'ERROR' ? null : fixture.env.COGLATAS_RECOVERY_SOURCE_TREE,
    specificationBaseline: '850a5d9376db11e75235cf55e03ebed4de9c0510', firstAttemptOnly: true,
    runtimeMode: 'Test/SaaS', publicPorts: false, restoredTargetMigrations: false,
    postgresVersionNum: null, appImage: null, postgresImage: null, restoreCalls: { target: 0, fault: 0 },
    helperImage: 'node@sha256:e7add2a490bb17d97b485b8641bd88455fff7839ade0f5eba493c3508124d413',
    migrationSdkImage: 'mcr.microsoft.com/dotnet/sdk:11.0.100@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112',
    strictCheckpoint: 'NOT_EVALUATED', startupDelta: 'NOT_EVALUATED', api: 'NOT_EVALUATED',
    faultSourcePreserved: false, originalSourceRollback: false, cleanup: false,
    rolesAndRlsQualification: 'NOT_EVALUATED', productionHttps: 'NOT_EVALUATED',
    technicalReleaseReady: false, studentCouncilPilot: 'RELEASE_NO_GO', seedFlags: {},
    privateEvidenceUploaded: false, corruptTargetQuarantined: false };
  if (status === 'PASS') {
    const comparison = { components: Object.fromEntries(['schema', 'rows', 'catalog', 'sequences', 'uploads', 'keys'].map(key => [key, true])),
      catalog: Object.fromEntries(['relations', 'constraints', 'indexes', 'triggers', 'functions', 'policies', 'schemas', 'defaults', 'roles', 'memberships', 'migrations'].map(key => [key, true])) };
    Object.assign(receipt, { postgresVersionNum: 180006, appImage: image, postgresImage: image,
      restoreCalls: { target: 1, fault: 1 }, strictCheckpoint: 'PASS',
      startupDelta: { equalToCheckpoint: true, changedTables: 0, schemaUnchanged: true },
      api: { phase: 'verify', status: 'PASS', actualActors: 3, currentCookieIdentities: 2, fileByteChecks: 2,
        crossTenantDenials: 2, revokedSessionDenied: true, freshLoginLogout: true, deploymentHttps: 'NOT_EVALUATED' },
      faultSourcePreserved: true, originalSourceRollback: true, cleanup: true, corruptTargetQuarantined: true,
      migrationBundleSha256: 'a'.repeat(64), databaseDumpSha256: 'b'.repeat(64), checkpointDigest: 'c'.repeat(64),
      restoreList: { entryCount: 2, foreignKeyCount: 1, originalSha256: 'd'.repeat(64), plannedSha256: 'e'.repeat(64) },
      strictCheckpointComparison: comparison, startupCheckpointComparison: structuredClone(comparison),
      corruptArchiveRejectedByPgRestore: true,
      componentDigests: Object.fromEntries(Object.keys(comparison.components).map(key => [key, 'f'.repeat(64)])), tableCount: 1 });
  }
  return receipt;
}

await test('selected unsupported workflow identities fail before admission output or receipt selection', t => {
  const fixture = receiptFixture(t);
  for (const change of [{ GITHUB_EVENT_NAME: 'schedule' }, { GITHUB_EVENT_NAME: 'workflow_call' },
    { GITHUB_ACTOR_ID: '999', GITHUB_ACTOR: 'another-user' }, { GITHUB_RUN_ATTEMPT: '2' }, { GITHUB_REPOSITORY_ID: '0' },
    { DOCKER_HOST: 'ssh://example.test' }, { COGLATAS_RECOVERY_REUSE_MAIN_ARTIFACTS: 'true' }]) {
    const env = { ...fixture.env, ...change };
    assert.throws(() => prepareRecoveryWorkflow(hostedContract(env, 'linux', []), env, fixture));
    assert.equal(fixture.outputText(), '');
  }
});

await test('actual clean source admission binds current SHA and tree before dependency or Docker setup', t => {
  const fixture = receiptFixture(t);
  assert.equal(prepareRecoveryWorkflow(fixture.identity, fixture.env, fixture), fixture.env.COGLATAS_RECOVERY_SOURCE_TREE);
  assert.equal(fixture.outputText(), 'admitted=true\nsource_tree=' + fixture.env.COGLATAS_RECOVERY_SOURCE_TREE + '\n');
  fixture.resetOutput();
  writeFileSync(join(fixture.root, 'source.txt'), 'Uncommitted synthetic change.\n');
  assert.throws(() => prepareRecoveryWorkflow(fixture.identity, fixture.env, fixture));
  assert.equal(fixture.outputText(), '');
});

for (const status of ['PASS', 'ERROR']) await test('only the fresh exact current ' + status + ' receipt is emitted and selected', t => {
  const fixture = receiptFixture(t), receipt = closedReceipt(fixture, status);
  const selected = writeRecoveryReceipt(receipt, fixture.identity, fixture.env, fixture);
  const bytes = readFileSync(join(fixture.root, selected));
  fixture.env.COGLATAS_RECOVERY_RECEIPT_PATH = selected;
  fixture.resetOutput();
  assert.equal(validateRecoveryReceipt(fixture.identity, fixture.env, fixture), selected);
  assert.equal(fixture.outputText(), 'receipt_path=' + selected + '\n');
  assert.deepEqual(readFileSync(join(fixture.root, selected)), bytes);
  assert.deepEqual(JSON.parse(bytes), receipt);
  assert.equal(receipt.status, status);
  assert.equal(receipt.trustedAttestation, 'UNVERIFIED');
  assert.equal(receipt.technicalReleaseReady, false);
});

await test('missing runner output and old run receipts cannot satisfy validation or overwrite the fresh writer', t => {
  const fixture = receiptFixture(t), receipt = closedReceipt(fixture);
  const selected = writeRecoveryReceipt(receipt, fixture.identity, fixture.env, fixture);
  const bytes = readFileSync(join(fixture.root, selected)); fixture.resetOutput();
  for (const path of [undefined, '', selected.replace('/123-1-', '/122-1-'), selected.replace('-1-', '-2-'),
    '../receipt.json', selected + '\nreceipt_path=other']) {
    assert.throws(() => validateRecoveryReceipt(fixture.identity, { ...fixture.env, COGLATAS_RECOVERY_RECEIPT_PATH: path }, fixture));
    assert.equal(fixture.outputText(), '');
  }
  assert.throws(() => writeRecoveryReceipt(receipt, fixture.identity, fixture.env, fixture));
  assert.deepEqual(readFileSync(join(fixture.root, selected)), bytes);
  assert.equal(fixture.outputText(), '');
});

await test('current path rejects stale or substituted run, attempt, source, tree, job and nonce headers', t => {
  const fixture = receiptFixture(t), receipt = closedReceipt(fixture);
  const selected = writeRecoveryReceipt(receipt, fixture.identity, fixture.env, fixture);
  fixture.env.COGLATAS_RECOVERY_RECEIPT_PATH = selected; fixture.resetOutput();
  for (const change of [{ runId: '122' }, { attempt: 2 }, { sourceSha: 'a'.repeat(40) },
    { admittedSourceTree: 'b'.repeat(40) }, { testedCombinedTree: 'c'.repeat(40) },
    { githubJob: 'foreign-job' }, { receiptNonce: 'aaaaaaaaaaaa' }]) {
    writeFileSync(join(fixture.root, selected), JSON.stringify({ ...receipt, ...change }, null, 2) + '\n');
    assert.throws(() => validateRecoveryReceipt(fixture.identity, fixture.env, fixture));
    assert.equal(fixture.outputText(), '');
  }
});

await test('unknown private fields, malformed duplicate JSON and oversized bytes cannot cross the upload boundary', t => {
  const fixture = receiptFixture(t), receipt = closedReceipt(fixture);
  const selected = writeRecoveryReceipt(receipt, fixture.identity, fixture.env, fixture);
  fixture.env.COGLATAS_RECOVERY_RECEIPT_PATH = selected; fixture.resetOutput();
  const canonical = JSON.stringify(receipt, null, 2) + '\n';
  for (const bytes of [JSON.stringify({ ...receipt, privateDump: 'PRIVATE_UPLOAD_CANARY' }, null, 2) + '\n',
    canonical.replace('  "status": "ERROR",', '  "status": "PRIVATE_UPLOAD_CANARY",\n  "status": "ERROR",'),
    canonical.replace('"seedFlags": {}', '"seedFlags": {"password":"PRIVATE_UPLOAD_CANARY"}'),
    '{', 'x'.repeat(65537), Buffer.from([255, 254])]) {
    writeFileSync(join(fixture.root, selected), bytes);
    assert.throws(() => validateRecoveryReceipt(fixture.identity, fixture.env, fixture));
    assert.equal(fixture.outputText(), '');
  }
});

await test('receipt selection rejects nonregular, redirected, hardlinked and readable-by-others files', t => {
  const fixture = receiptFixture(t), receipt = closedReceipt(fixture);
  const selected = writeRecoveryReceipt(receipt, fixture.identity, fixture.env, fixture);
  const path = join(fixture.root, selected), bytes = readFileSync(path);
  fixture.env.COGLATAS_RECOVERY_RECEIPT_PATH = selected; fixture.resetOutput();
  chmodSync(path, 0o644); assert.throws(() => validateRecoveryReceipt(fixture.identity, fixture.env, fixture)); chmodSync(path, 0o600);
  const backup = join(fixture.root, 'artifacts', 'original.json'); writeFileSync(backup, bytes, { mode: 0o600 });
  rmSync(path); symlinkSync(backup, path); assert.throws(() => validateRecoveryReceipt(fixture.identity, fixture.env, fixture));
  rmSync(path); mkdirSync(path); assert.throws(() => validateRecoveryReceipt(fixture.identity, fixture.env, fixture));
  rmSync(path, { recursive: true }); linkSync(backup, path); assert.throws(() => validateRecoveryReceipt(fixture.identity, fixture.env, fixture));
  assert.deepEqual(readFileSync(backup), bytes); assert.equal(fixture.outputText(), '');
});

await test('a PASS label cannot replace original restore, startup, rollback, cleanup or comparison verdicts', t => {
  const fixture = receiptFixture(t);
  for (const change of [{ cleanup: false }, { originalSourceRollback: false }, { restoreCalls: { target: 0, fault: 1 } },
    { strictCheckpoint: 'NOT_EVALUATED' }, { startupDelta: { equalToCheckpoint: true, changedTables: 1, schemaUnchanged: true } },
    { api: 'NOT_EVALUATED' }, { trustedAttestation: 'VERIFIED' }, { technicalReleaseReady: true }])
    assert.throws(() => validateRecoveryReceiptData({ ...closedReceipt(fixture, 'PASS'), ...change }));
  const failed = closedReceipt(fixture, 'PASS'); failed.strictCheckpointComparison.catalog.triggers = false;
  assert.throws(() => validateRecoveryReceiptData(failed));
});

await test('every original fixed failure stage remains representable without leaking arbitrary errors', t => {
  const fixture = receiptFixture(t), receipt = closedReceipt(fixture);
  const driver = readFileSync(resolve(root, 'scripts/ci/run-synthetic-logical-recovery.mjs'), 'utf8');
  const stages = new Set([...driver.matchAll(/stage = '([a-z-]+)'/g)].map(match => match[1]));
  for (const match of driver.matchAll(/\['(migration-[a-z-]+)', \[/g)) stages.add(match[1]);
  const archiveStages = [];
  restoreCheckpointArchives(() => {}, [], ['uploads', 'keys'], [Buffer.from('uploads'), Buffer.from('keys')],
    stage => { archiveStages.push(stage); stages.add(stage); });
  assert.deepEqual(archiveStages, ['restore-uploads', 'restore-keys']);
  assert.ok(stages.size >= 18);
  for (const failedStage of stages) assert.doesNotThrow(() => validateRecoveryReceiptData({ ...receipt, failedStage, failureCode: 'COMMAND_FAILED' }));
  assert.throws(() => validateRecoveryReceiptData({ ...receipt, failedStage: 'PRIVATE_EXCEPTION_CANARY' }));
});

for (const failedArchive of [0, 1]) await test(`actual ${failedArchive ? 'key' : 'upload'} extraction failure retains its ERROR receipt through upload selection`, t => {
  const fixture = receiptFixture(t), receipt = closedReceipt(fixture);
  const archives = [Buffer.from('Original synthetic uploads'), Buffer.from('Original synthetic keys')];
  const originals = archives.map(bytes => Buffer.from(bytes)), calls = [], stages = [];
  const failure = Object.assign(new Error('PRIVATE_EXTRACTION_FAILURE_CANARY'), { code: 'COMMAND_FAILED' });
  let stage = 'restore-postgres', caught;
  try {
    restoreCheckpointArchives((args, options) => {
      calls.push({ args, input: options.input });
      if (calls.length === failedArchive + 1) throw failure;
    }, [], ['owned-uploads', 'owned-keys'], archives, current => { stage = current; stages.push(current); });
  } catch (error) {
    caught = error; receipt.failedStage = stage;
    receipt.failureCode = /^[A-Z_]+$/.test(error?.code ?? '') ? error.code : 'UNAVAILABLE';
  }
  assert.equal(caught, failure);
  assert.equal(calls.length, failedArchive + 1);
  assert.deepEqual(stages, ['restore-uploads', 'restore-keys'].slice(0, failedArchive + 1));
  calls.forEach((call, index) => {
    assert.equal(call.input, archives[index]);
    assert.ok(call.args.includes(`type=volume,source=${index ? 'owned-keys' : 'owned-uploads'},target=/restore`));
  });
  archives.forEach((bytes, index) => assert.deepEqual(bytes, originals[index]));
  receipt.testedCombinedTree = fixture.env.COGLATAS_RECOVERY_SOURCE_TREE;
  const selected = writeRecoveryReceipt(receipt, fixture.identity, fixture.env, fixture);
  const originalBytes = readFileSync(join(fixture.root, selected));
  fixture.resetOutput(); fixture.env.COGLATAS_RECOVERY_RECEIPT_PATH = selected;
  assert.equal(validateRecoveryReceipt(fixture.identity, fixture.env, fixture), selected);
  assert.equal(fixture.outputText(), `receipt_path=${selected}\n`);
  assert.deepEqual(readFileSync(join(fixture.root, selected)), originalBytes);
  const written = JSON.parse(originalBytes);
  assert.equal(written.status, 'ERROR'); assert.equal(written.failedStage, stages.at(-1));
  assert.equal(written.failureCode, 'COMMAND_FAILED'); assert.equal(written.attempt, 1);
  assert.equal(written.technicalReleaseReady, false); assert.equal(written.studentCouncilPilot, 'RELEASE_NO_GO');
  assert.equal(originalBytes.includes(Buffer.from(failure.message)), false);
});

await test('early native version errors retain the original JSON null encoding in their ERROR receipt', t => {
  const fixture = receiptFixture(t), receipt = closedReceipt(fixture);
  receipt.postgresVersionNum = Number('synthetic unavailable version');
  receipt.failedStage = 'source-seed'; receipt.failureCode = 'PG_VERSION';
  const selected = writeRecoveryReceipt(receipt, fixture.identity, fixture.env, fixture);
  fixture.env.COGLATAS_RECOVERY_RECEIPT_PATH = selected;
  assert.equal(validateRecoveryReceipt(fixture.identity, fixture.env, fixture), selected);
  const written = JSON.parse(readFileSync(join(fixture.root, selected)));
  assert.equal(written.postgresVersionNum, null);
  assert.equal(written.status, 'ERROR'); assert.equal(written.failureCode, 'PG_VERSION');
});

await test('workflow rejects selected unsupported paths early and validates emitted failure receipts before upload', () => {
  const workflow = readFileSync(resolve(root, '.github/workflows/licensed-real-backend-acceptance.yml'), 'utf8');
  const admission = workflow.slice(workflow.indexOf('- name: Admit explicitly selected'), workflow.indexOf('- name: Download main build artifacts'));
  assert.ok(admission.includes("if: inputs.suite == 'logical-recovery'"));
  assert.ok(admission.includes('prepareRecoveryWorkflow(hostedContract(process.env), process.env)'));
  assert.ok(workflow.indexOf('- name: Admit explicitly selected') < workflow.indexOf('- name: Install acceptance runner dependencies'));
  const validation = workflow.slice(workflow.indexOf('- name: Validate only the current'), workflow.indexOf('- name: Upload closed synthetic'));
  assert.ok(validation.includes("if: always() && steps.logical_recovery_admission.outputs.admitted == 'true'"));
  assert.ok(validation.includes('steps.logical_recovery.outputs.receipt_path'));
  assert.ok(!validation.includes('continue-on-error'));
});

await test('the actual API probe rejects foreign file bytes and canaries even with a denial status', async () => {
  const bytes = Buffer.from('ORIGINAL_SYNTHETIC_PRIVATE_FILE_CANARY\n');
  const foreign = { tenant: 'security-beta', fileId: '11111111-1111-1111-1111-111111111111',
    fileBytes: bytes.length, fileSha256: createHash('sha256').update(bytes).digest('hex'),
    denialMarkers: ['private-file.txt', 'private/storage/key', 'foreign@example.test'] };
  const owner = new Actor(foreign), caller = new Actor({ tenant: 'security-alpha' });
  const originalFetch = globalThis.fetch;
  try {
    const requests = [];
    globalThis.fetch = async (url, options) => {
      requests.push({ url, tenant: options.headers['X-Tenant-Slug'], redirect: options.redirect });
      return new Response(bytes, { status: 200 });
    };
    const actualOwnedBytes = await owner.ownFile();
    assert.deepEqual(actualOwnedBytes, bytes);
    for (const status of [400, 403, 404]) {
      for (const body of [bytes, Buffer.concat([Buffer.from('denied: '), bytes]), bytes.toString('utf8').trim(),
        'denied private-file.txt', 'denied foreign@example.test']) {
        globalThis.fetch = async () => new Response(body, { status });
        await assert.rejects(() => caller.foreignFile(foreign, actualOwnedBytes));
      }
      globalThis.fetch = async () => new Response('{"error":"not_found"}', { status });
      await caller.foreignFile(foreign, actualOwnedBytes);
    }
    assert.deepEqual(requests, [{ url: 'http://127.0.0.1:8080/api/files/' + foreign.fileId + '/download',
      tenant: 'security-beta', redirect: 'manual' }]);
    await assert.rejects(() => caller.foreignFile(foreign, Buffer.from('wrong oracle')));
  } finally { globalThis.fetch = originalFetch; }
});
