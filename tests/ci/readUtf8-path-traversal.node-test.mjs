import assert from 'node:assert/strict';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';

import {
  loadOsPortabilityContract,
  verifyRepositoryOsPortability
} from '../../scripts/ci/os-portability-contract.mjs';

// Use the real contract to ensure each rejection is caused by its selected
// path field, not by unrelated missing or outdated contract fields.
test('OS portability rejects malformed workflow paths at the repository boundary', async () => {
  const original = await loadOsPortabilityContract();
  const directory = await mkdtemp(path.join(os.tmpdir(), 'coglatas-path-fixture-'));
  try {
    const contractPath = path.join(directory, 'candidate.json');
    const invalidPaths = [
      '../../outside-fixture.yml',
      path.resolve(directory, 'outside-fixture.yml'),
      '..\\..\\outside-fixture.yml',
      '../.\\/../outside-fixture.yml',
      './subdir/../../outside-fixture.yml',
      'a/b/c/../../../..',
      '..',
      '../'
    ];
    for (const workflow of invalidPaths) {
      const candidate = { ...original, workflow };
      await writeFile(contractPath, JSON.stringify(candidate), 'utf8');
      await assert.rejects(
        () => verifyRepositoryOsPortability(process.cwd(), { contractPath }),
        /workflow must be a normalized repository-relative path/u
      );
    }
  } finally {
    await rm(directory, { recursive: true, force: true });
  }
});

test('OS portability rejects invalid nested contract paths', async () => {
  const original = await loadOsPortabilityContract();
  const directory = await mkdtemp(path.join(os.tmpdir(), 'coglatas-field-fixture-'));
  try {
    const contractPath = path.join(directory, 'candidate.json');
    for (const [section, field, value] of [
      ['toolchain', 'dotnetGlobalJson', '../global.json'],
      ['dotnet', 'solution', '../../outside-fixture.slnx']
    ]) {
      const candidate = structuredClone(original);
      candidate[section][field] = value;
      await writeFile(contractPath, JSON.stringify(candidate), 'utf8');
      await assert.rejects(
        () => verifyRepositoryOsPortability(process.cwd(), { contractPath }),
        error => error instanceof Error &&
          error.message.startsWith(section + '.' + field + ' must be a normalized repository-relative path:')
      );
    }
  } finally {
    await rm(directory, { recursive: true, force: true });
  }
});

test('OS portability accepts the real source-resolvable relative paths', async () => {
  const original = await loadOsPortabilityContract();
  const directory = await mkdtemp(path.join(os.tmpdir(), 'coglatas-valid-fixture-'));
  try {
    const contractPath = path.join(directory, 'candidate.json');
    await writeFile(contractPath, JSON.stringify(original), 'utf8');
    const result = await verifyRepositoryOsPortability(process.cwd(), { contractPath });
    assert.deepEqual(result.matrix, original.matrix);
    assert.equal(result.portableTestClasses, original.dotnet.testClasses.length);
    assert.equal(result.minimumDotnetTests, original.dotnet.minimumTests);
    assert.ok(result.trackedPaths > 0);
    assert.equal(result.runtimeValidated, false);
  } finally {
    await rm(directory, { recursive: true, force: true });
  }
});
