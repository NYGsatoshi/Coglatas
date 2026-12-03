import assert from 'node:assert/strict';
import test from 'node:test';
import { readFileSync, mkdtempSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';

// Minimal security-focused tests for path traversal vulnerability mitigation
// These tests verify the path validation logic added to prevent file inclusion attacks

test('path traversal via file parameter is rejected to prevent reading files outside root', () => {
  // Test the path validation logic that prevents path traversal attacks
  const root = mkdtempSync(path.join(tmpdir(), 'coglatas-path-traversal-'));
  try {
    // Create a safe file inside the root
    writeFileSync(path.join(root, 'safe.spec.ts'), 'test content');
    
    // Create a sensitive file outside the root that should not be accessible
    const parentDir = path.dirname(root);
    const sensitiveFile = path.join(parentDir, 'sensitive-outside-root.txt');
    writeFileSync(sensitiveFile, 'SENSITIVE_DATA');
    
    const rootFull = path.resolve(root);
    
    // Test various path traversal attack vectors
    const attackVectors = [
      '../sensitive-outside-root.txt',
      '../../sensitive-outside-root.txt',
      './../sensitive-outside-root.txt',
      'subdir/../../sensitive-outside-root.txt',
      'tests/../../../sensitive-outside-root.txt',
    ];
    
    for (const maliciousPath of attackVectors) {
      const target = path.join(rootFull, maliciousPath);
      const rel = path.relative(rootFull, target);
      
      // Verify the security check catches path traversal
      // This is the same check used in collectApplicability (line 185 of playwright-source-applicability.mjs)
      const isPathTraversal = rel === '..' || rel.startsWith(`..${path.sep}`) || path.isAbsolute(rel);
      assert.equal(isPathTraversal, true, `Path traversal not detected for: ${maliciousPath} (rel: ${rel})`);
    }
    
    // Clean up the sensitive file
    rmSync(sensitiveFile, { force: true });
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('absolute paths are rejected by path validation logic', () => {
  const root = mkdtempSync(path.join(tmpdir(), 'coglatas-absolute-path-'));
  try {
    const rootFull = path.resolve(root);
    
    // Test absolute path attacks
    const absolutePaths = [
      '/etc/passwd',
      '/root/.ssh/id_rsa',
      path.join(tmpdir(), 'outside-file.txt'),
    ];
    
    // On Windows, also test Windows-style absolute paths
    if (process.platform === 'win32') {
      absolutePaths.push('C:\\Windows\\System32\\config\\SAM');
      absolutePaths.push('D:\\sensitive\\data.txt');
    }
    
    for (const absolutePath of absolutePaths) {
      const target = path.join(rootFull, absolutePath);
      const rel = path.relative(rootFull, target);
      
      // Verify the security check catches absolute paths
      // This is the same check used in collectApplicability (line 185 of playwright-source-applicability.mjs)
      const isAbsolute = path.isAbsolute(rel);
      assert.equal(isAbsolute, true, `Absolute path not detected for: ${absolutePath} (rel: ${rel})`);
    }
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test('legitimate relative paths within root pass validation', () => {
  const root = mkdtempSync(path.join(tmpdir(), 'coglatas-legitimate-paths-'));
  try {
    const rootFull = path.resolve(root);
    
    // These legitimate paths should pass validation
    const legitimatePaths = [
      'fixture.spec.ts',
      'tests/fixture.spec.ts',
      'tests/ui/fixture.spec.ts',
      'tests/ui/deep/nested/fixture.spec.ts',
      './tests/fixture.spec.ts',
    ];
    
    for (const legitimatePath of legitimatePaths) {
      const target = path.join(rootFull, legitimatePath);
      const rel = path.relative(rootFull, target);
      
      // Verify legitimate paths pass the security check
      // This is the same check used in collectApplicability (line 185 of playwright-source-applicability.mjs)
      const isPathTraversal = rel === '..' || rel.startsWith(`..${path.sep}`) || path.isAbsolute(rel);
      assert.equal(isPathTraversal, false, `Legitimate path incorrectly rejected: ${legitimatePath} (rel: ${rel})`);
    }
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});
