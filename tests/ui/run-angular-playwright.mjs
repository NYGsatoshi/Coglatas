import { spawn } from 'node:child_process';
import { stat } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import { staticPlaywrightWorkerArgs } from './static-playwright-workers.mjs';
import { staticPlaywrightShardArgs } from './static-playwright-shard.mjs';
import { assertStaticEvidenceInvocation, runWithExecutionEvidence, staticSuiteFiles } from './frontend-execution-evidence.mjs';

const port = Number(process.env.PLAYWRIGHT_PORT ?? 4173);
const baseURL = process.env.PLAYWRIGHT_BASE_URL ?? `http://127.0.0.1:${port}`;
const shouldSkipBuild = process.env.PLAYWRIGHT_SKIP_BUILD === '1';
const distRoot = path.resolve(process.env.PLAYWRIGHT_STATIC_ROOT ?? path.join(process.cwd(), 'frontend/dist/coglatas-web'));
const distIndexPath = path.join(distRoot, 'index.html');
const serverPath = fileURLToPath(new URL('./serve-static.mjs', import.meta.url));
const playwrightCli = fileURLToPath(new URL('../../node_modules/@playwright/test/cli.js', import.meta.url));
const evidenceReporter = fileURLToPath(new URL('./frontend-execution-reporter.mjs', import.meta.url));
const playwrightArgs = process.argv.slice(2);
const evidenceEnabled = process.env.COGLATAS_FRONTEND_EXECUTION_EVIDENCE === '1';
if (evidenceEnabled) {
  assertStaticEvidenceInvocation(process.env, playwrightArgs);
  if (process.env.COGLATAS_STATIC_PLAYWRIGHT_SHARD || (process.env.COGLATAS_STATIC_PLAYWRIGHT_SHARD_AUTH || '0') !== '0') {
    throw new Error('Frontend execution evidence requires the complete static suite.');
  }
  if (distRoot !== path.resolve('frontend/dist/coglatas-web')) {
    throw new Error('Frontend execution evidence requires the standard static build directory.');
  }
}
let server = null;

let exitCode = 1;

try {
  const helperExitCode = await runCommand(process.execPath, [
    '--test',
    'tests/ui/student-council-pilot-helpers.node-test.mjs',
    'tests/ui/group-keyboard-observation.node-test.mjs',
    'tests/ui/search-drawer-observation.node-test.mjs',
    'tests/ui/image-keyboard-observation.node-test.mjs',
    'tests/ui/public-https-golden-path-helpers.node-test.mjs',
    'tests/ui/student-council-pilot-origin-guard.node-test.mjs',
    'tests/ui/static-playwright-workers.node-test.mjs',
    'tests/ui/static-playwright-shard.node-test.mjs',
    'tests/ui/settled-scroll-position.node-test.mjs'
  ]);
  if (helperExitCode !== 0) {
    throw new Error(`Angular Playwright helper tests failed with exit code ${helperExitCode}.`);
  }

  await ensureAngularBuild();
  server = spawn(process.execPath, [serverPath, '--port', String(port)], {
    cwd: process.cwd(),
    env: { ...process.env, PLAYWRIGHT_PORT: String(port) },
    stdio: ['ignore', 'inherit', 'inherit']
  });

  await waitForHealth(`${baseURL}/health`);

  exitCode = evidenceEnabled
    ? await runWithExecutionEvidence({ env: { ...process.env, PLAYWRIGHT_BASE_URL: baseURL }, runPlaywright })
    : await runPlaywright();
} finally {
  await stopServer();
}

process.exit(exitCode);

function runPlaywright(phase = 'execution', environment = process.env) {
  return new Promise((resolve) => {
    const discoveryArgs = phase === 'discovery' ? ['--list', `--reporter=${evidenceReporter}`] : [];
    // CLI override applies only to the exact full static, prebuilt CI suite.
    // The canonical config keeps workers: 1 for all other test entrypoints.
    const child = spawn(process.execPath, [
      playwrightCli, 'test', ...staticSuiteFiles, ...playwrightArgs, ...discoveryArgs,
      ...(phase === 'execution' ? staticPlaywrightWorkerArgs(process.env, playwrightArgs) : []),
      ...(phase === 'execution' && !evidenceEnabled ? staticPlaywrightShardArgs(process.env, playwrightArgs) : []),
    ], {
      cwd: process.cwd(),
      env: { ...environment, PLAYWRIGHT_BASE_URL: baseURL },
      stdio: 'inherit'
    });

    child.on('error', () => resolve(1));
    child.on('exit', (code) => resolve(code ?? 1));
  });
}

async function waitForHealth(url) {
  const deadline = Date.now() + 120_000;
  let lastError;

  while (Date.now() < deadline) {
    if (server?.exitCode !== null) {
      throw new Error(`Angular Playwright static server exited with code ${server.exitCode}.`);
    }

    try {
      const response = await fetch(url);
      if (response.ok) {
        return;
      }
    } catch (error) {
      lastError = error;
    }

    await new Promise((resolve) => setTimeout(resolve, 250));
  }

  throw new Error(`Timed out waiting for ${url}.${lastError ? ` Last error: ${lastError}` : ''}`);
}

async function ensureAngularBuild() {
  if (!shouldSkipBuild) {
    const buildExitCode = await runBuildCommand();
    if (buildExitCode !== 0) {
      throw new Error(`Angular build failed with exit code ${buildExitCode}.`);
    }
  }

  try {
    const stats = await stat(distIndexPath);
    if (!stats.isFile()) {
      throw new Error('Angular build output index.html was not created.');
    }
  } catch (error) {
    throw new Error(
      shouldSkipBuild
        ? `PLAYWRIGHT_SKIP_BUILD=1 was set, but ${distIndexPath} is missing.`
        : `Angular build completed without producing ${distIndexPath}.`,
      { cause: error }
    );
  }
}

function runBuildCommand() {
  if (process.platform === 'win32') {
    return runCommand(process.env.ComSpec ?? 'cmd.exe', ['/d', '/s', '/c', 'npm --prefix frontend run build']);
  }

  return runCommand('npm', ['--prefix', 'frontend', 'run', 'build']);
}

function runCommand(command, args) {
  return new Promise((resolve) => {
    const child = spawn(command, args, {
      cwd: process.cwd(),
      env: { ...process.env },
      stdio: 'inherit'
    });

    child.on('exit', (code) => resolve(code ?? 1));
  });
}

function stopServer() {
  return new Promise((resolve) => {
    if (!server || server.exitCode !== null) {
      resolve();
      return;
    }

    const timeout = setTimeout(() => {
      server.kill('SIGKILL');
      resolve();
    }, 2_000);

    server.once('exit', () => {
      clearTimeout(timeout);
      resolve();
    });

    server.kill('SIGTERM');
  });
}
