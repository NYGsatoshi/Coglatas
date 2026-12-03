import assert from 'node:assert/strict';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';

import {
  verifyRepositoryOsPortability
} from '../../scripts/ci/os-portability-contract.mjs';

// Helper to create a base contract for testing
function createBaseContract(workflowPath) {
  return {
    schemaVersion: 1,
    name: 'os-portability',
    issue: 590,
    workflow: workflowPath,
    matrix: ['ubuntu-latest', 'windows-latest', 'macos-latest'],
    toolchain: {
      dotnetGlobalJson: 'global.json',
      nodeMajor: 22,
      npmVersion: '10.9.2',
      packageManagerManifests: []
    },
    dependencyRoots: ['.', 'coglatas-frontend'],
    dotnet: {
      solution: 'Coglatas.slnx',
      configuration: 'Release',
      testFilter: 'Portability=CrossPlatform',
      minimumTests: 25,
      trait: { name: 'Portability', value: 'CrossPlatform' },
      testClasses: []
    },
    frontend: {
      workspace: 'coglatas-frontend',
      buildScript: 'build',
      helperScripts: ['lint']
    },
    compatCritical: {
      contract: 'contract.json',
      profile: 'os-portability',
      executeBrowserInMatrix: false
    },
    boundaries: {
      realBrowser: { matrixMode: 'excluded', ownerIssue: 587 },
      databaseIntegration: { matrixMode: 'excluded', ownerWorkflow: '.github/workflows/ci.yml' },
      docker: { matrixMode: 'excluded', ownerWorkflow: '.github/workflows/ci.yml' }
    },
    assumptions: [
      { id: 'shell', matrixHandling: 'portable', enforcement: 'test' }
    ]
  };
}

test('readUtf8 prevents path traversal attacks with various exploit patterns', async () => {
  const testDir = await mkdtemp(path.join(os.homedir(), 'coglatas-path-traversal-'));
  const maliciousContract = path.join(testDir, 'malicious.contract.json');
  
  try {
    // Test various path traversal exploit patterns
    const exploitPatterns = [
      { path: '../../../etc/passwd', desc: 'Unix parent directory traversal' },
      { path: '/etc/passwd', desc: 'absolute Unix path' },
      { path: '..\\..\\..\\windows\\system32\\config\\sam', desc: 'Windows parent directory traversal' },
      { path: '../.\\/../etc/passwd', desc: 'mixed path separators' },
      { path: './subdir/../../etc/passwd', desc: 'relative then parent traversal' },
      { path: 'a/b/c/../../../..', desc: 'multiple parent traversals' },
      { path: '..', desc: 'bare parent directory' },
      { path: '../', desc: 'parent directory with trailing slash' }
    ];
    
    for (const { path: exploitPath, desc } of exploitPatterns) {
      const contract = createBaseContract(exploitPath);
      await writeFile(maliciousContract, JSON.stringify(contract), 'utf8');
      
      await assert.rejects(
        () => verifyRepositoryOsPortability(testDir, { contractPath: maliciousContract }),
        /Invalid file path|normalized repository-relative path/u,
        `Should reject ${desc}: ${exploitPath}`
      );
    }
    
  } finally {
    await rm(testDir, { recursive: true, force: true });
  }
});

test('readUtf8 rejects path traversal in different contract fields', async () => {
  const testDir = await mkdtemp(path.join(os.homedir(), 'coglatas-field-traversal-'));
  const maliciousContract = path.join(testDir, 'field.contract.json');
  
  try {
    // Test path traversal in different contract fields
    const fieldTests = [
      { field: 'toolchain.dotnetGlobalJson', value: '../global.json', desc: 'toolchain path' },
      { field: 'dotnet.solution', value: '../../solution.slnx', desc: 'solution path' }
    ];
    
    for (const { field, value, desc } of fieldTests) {
      const contract = createBaseContract('.github/workflows/valid.yml');
      const parts = field.split('.');
      if (parts.length === 2) {
        contract[parts[0]][parts[1]] = value;
      }
      
      await writeFile(maliciousContract, JSON.stringify(contract), 'utf8');
      
      await assert.rejects(
        () => verifyRepositoryOsPortability(testDir, { contractPath: maliciousContract }),
        /Invalid file path|normalized repository-relative path/u,
        `Should reject path traversal in ${desc}`
      );
    }
    
  } finally {
    await rm(testDir, { recursive: true, force: true });
  }
});

test('readUtf8 allows valid relative paths within repository', async () => {
  const testDir = await mkdtemp(path.join(os.homedir(), 'coglatas-valid-paths-'));
  
  try {
    // Create minimal valid structure
    await writeFile(path.join(testDir, 'global.json'), JSON.stringify({
      sdk: { version: '9.0.101', rollForward: 'disable', allowPrerelease: false }
    }), 'utf8');
    
    await writeFile(path.join(testDir, 'Coglatas.slnx'), '<Solution />', 'utf8');
    
    const validContract = createBaseContract('.github/workflows/os-portability.yml');
    const contractPath = path.join(testDir, 'test.contract.json');
    await writeFile(contractPath, JSON.stringify(validContract), 'utf8');
    
    // This should NOT throw with "Invalid file path" - valid relative paths should be allowed
    // Note: Will fail for other reasons (missing files) but NOT for path traversal
    try {
      await verifyRepositoryOsPortability(testDir, { contractPath });
    } catch (error) {
      // Ensure the error is NOT about invalid file path (path traversal)
      assert.doesNotMatch(error.message, /Invalid file path/u, 
        'Valid relative paths should not trigger path traversal protection');
    }
    
  } finally {
    await rm(testDir, { recursive: true, force: true });
  }
});
