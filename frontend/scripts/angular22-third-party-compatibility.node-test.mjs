import assert from 'node:assert/strict';
import { access, readFile } from 'node:fs/promises';
import test from 'node:test';

const angularJson = JSON.parse(await readFile(new URL('../angular.json', import.meta.url), 'utf8')),
  frontendPackageLock = JSON.parse(await readFile(new URL('../package-lock.json', import.meta.url), 'utf8')),
  coglatasPackageJson = JSON.parse(await readFile(new URL('../../coglatas-frontend/package.json', import.meta.url), 'utf8')),
  coglatasPackageLock = JSON.parse(await readFile(new URL('../../coglatas-frontend/package-lock.json', import.meta.url), 'utf8')),
  expectedDependencies = {
    '@lucide/angular': '1.87.0',
    // This major update is explicitly part of the coordinated .NET 11 migration PR.
    '@microsoft/signalr': '11.0.0',
    '@syncfusion/ej2-angular-gantt': '34.2.8',
    '@syncfusion/ej2-angular-grids': '35.2.15',
    '@syncfusion/ej2-angular-inputs': '35.2.15',
    '@syncfusion/ej2-angular-popups': '35.2.12',
    'ag-grid-angular': '36.3.0',
    'ag-grid-community': '36.3.0',
    rxjs: '7.8.2',
    tslib: '2.9.1',
    'zone.js': '0.16.3',
  },
  qualifiedJsdomRanges = Object.freeze({ '30.1.3': '^30.1.3', '31.0.0': '^31.0.0', '31.0.1': '^31.0.0' }),
  expectedDevDependencies = {
    '@angular-devkit/build-angular': '22.3.0',
    '@storybook/angular': '11.0.2',
    jsdom: '30.1.3',
    storybook: '11.0.2',
    vitest: '5.1.2',
  },
  packageJson = JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'));

// Node's test runner owns completion and reports callback failures.

void test('keeps Angular 22.3 chokidar 6 peer isolated from webpack watcher 5', () => {
  assert.equal(packageJson.overrides['@angular-devkit/core'], '22.3.0');
  const rootDevKit = frontendPackageLock.packages['node_modules/@angular-devkit/core'];
  assert.equal(rootDevKit?.version, '22.3.0');
  assert.equal(rootDevKit?.peerDependencies?.chokidar, '^6.0.0');
  assert.match(rootDevKit?.integrity ?? '', /^sha512-/u);

  const rootWatcher = frontendPackageLock.packages['node_modules/chokidar'];
  assert.equal(rootWatcher?.version, '6.0.0');
  assert.match(rootWatcher?.integrity ?? '', /^sha512-/u);
  assert.equal(frontendPackageLock.packages['node_modules/readdirp']?.version, '5.1.1');

  const webpackServer = frontendPackageLock.packages['node_modules/webpack-dev-server'];
  assert.equal(webpackServer?.dependencies?.chokidar, '^5.0.0');
  const nestedWatcher = frontendPackageLock.packages['node_modules/webpack-dev-server/node_modules/chokidar'];
  assert.equal(nestedWatcher?.version, '5.0.0');
  assert.match(nestedWatcher?.integrity ?? '', /^sha512-/u);
});

void test('keeps the reviewed Angular 22 third-party versions pinned in manifests and lockfile', () => {
  for (const [dependencyType, expected] of [
    ['dependencies', expectedDependencies],
    ['devDependencies', expectedDevDependencies],
  ]) {
    for (const [name, version] of Object.entries(expected)) {
      // Keep each accepted dependency candidate exact (no semver ranges).
      // Explicitly reviewed jsdom candidates retain exact manifest and lockfile matching.
      const permitted = name === 'jsdom' ? Object.keys(qualifiedJsdomRanges) : [version];
      const manifestVersion = packageJson[dependencyType][name];
      assert.ok(permitted.includes(manifestVersion),
        `${name} drifted outside the explicitly reviewed version candidates`);
      assert.equal(frontendPackageLock.packages[''][dependencyType][name], manifestVersion,
        `${name} lockfile root differs from the manifest`);
      const installed = frontendPackageLock.packages[`node_modules/${name}`];
      assert.equal(installed?.version, manifestVersion,
        `${name} lockfile node differs from the manifest`);
      assert.match(installed?.integrity ?? '', /^sha512-/u,
        `${name} must retain its immutable registry integrity`);
    }
  }
});


test('keeps the coordinated Storybook 11.0.2 dependency graph pinned in both workspaces', () => {
  const version = '11.0.2';
  const core = ['storybook', '@storybook/angular'];
  const addons = ['@storybook/addon-a11y', '@storybook/addon-docs', '@storybook/addon-onboarding'];
  for (const [workspace, manifest, lockfile, direct] of [
    ['frontend', packageJson, frontendPackageLock, core],
    ['coglatas-frontend', coglatasPackageJson, coglatasPackageLock, [...core, ...addons]],
  ]) {
    for (const name of direct) {
      assert.equal(manifest.devDependencies[name], version, `${workspace}: ${name} manifest version`);
      assert.equal(lockfile.packages[''].devDependencies[name], version,
        `${workspace}: ${name} lockfile root version`);
    }
    for (const name of [...direct, '@storybook/builder-webpack5', '@storybook/core-webpack']) {
      const installed = lockfile.packages[`node_modules/${name}`];
      assert.equal(installed?.version, version, `${workspace}: ${name} installed version`);
      assert.match(installed?.integrity ?? '', /^sha512-/u,
        `${workspace}: ${name} registry integrity`);
    }
    assert.equal(lockfile.packages['node_modules/@storybook/angular'].dependencies['@storybook/builder-webpack5'],
      version, `${workspace}: Angular builder dependency`);
    assert.equal(lockfile.packages['node_modules/@storybook/builder-webpack5'].dependencies['@storybook/core-webpack'],
      version, `${workspace}: webpack core dependency`);
  }
  // Storybook 11 Docs uses React and React DOM directly instead of the v10 shim.
  const docs = coglatasPackageLock.packages['node_modules/@storybook/addon-docs'];
  assert.equal(docs.dependencies['react'], '^18.0.0 || ^19.0.0');
  assert.equal(docs.dependencies['react-dom'], '^18.0.0 || ^19.0.0');
  assert.equal(Object.hasOwn(docs.dependencies, '@storybook/react-dom-shim'), false);
  assert.equal(Object.keys(coglatasPackageLock.packages).some(
    (name) => name.endsWith('/@storybook/react-dom-shim')), false);
  const react = coglatasPackageLock.packages['node_modules/react'];
  const reactDom = coglatasPackageLock.packages['node_modules/react-dom'];
  assert.match(react?.version ?? '', /^(18|19)\.\d+\.\d+$/u);
  assert.equal(reactDom?.version, react.version);
  assert.match(react?.integrity ?? '', /^sha512-/u);
  assert.match(reactDom?.integrity ?? '', /^sha512-/u);
});

test('keeps the approved Angular 22.3.2 runtime and compiler patches pinned in both workspaces', () => {
  const runtime = ['@angular/animations', '@angular/common', '@angular/compiler', '@angular/core',
    '@angular/forms', '@angular/platform-browser', '@angular/router'];
  for (const [workspace, manifest, lockfile] of [
    ['frontend', packageJson, frontendPackageLock],
    ['coglatas-frontend', coglatasPackageJson, coglatasPackageLock],
  ]) {
    for (const name of [...runtime, '@angular/platform-browser-dynamic', '@angular/compiler-cli']) {
      const section = Object.hasOwn(manifest.dependencies ?? {}, name) ? 'dependencies' : 'devDependencies';
      assert.equal(manifest[section][name], '22.3.2', `${workspace}: ${name} manifest`);
      assert.equal(lockfile.packages[''][section][name], '22.3.2', `${workspace}: ${name} lock root`);
      const installed = lockfile.packages[`node_modules/${name}`];
      assert.equal(installed?.version, '22.3.2', `${workspace}: ${name} installed version`);
      assert.match(installed?.integrity ?? '', /^sha512-/u, `${workspace}: ${name} integrity`);
    }
    assert.equal(lockfile.packages['node_modules/vitest']?.version, '5.1.2', `${workspace}: Vitest`);
    assert.match(lockfile.packages['node_modules/vitest']?.integrity ?? '', /^sha512-/u);
  }
  assert.equal(packageJson.devDependencies['@vitest/coverage-istanbul'], '5.1.2');
  assert.equal(frontendPackageLock.packages[''].devDependencies['@vitest/coverage-istanbul'], '5.1.2');
  assert.equal(frontendPackageLock.packages['node_modules/@vitest/coverage-istanbul']?.version, '5.1.2');
  assert.match(frontendPackageLock.packages['node_modules/@vitest/coverage-istanbul']?.integrity ?? '', /^sha512-/u);
});

void test('retains one explicitly qualified jsdom version across both Angular workspaces', () => {
  const frontendJsdom = frontendPackageLock.packages['node_modules/jsdom']?.version;
  assert.ok(Object.hasOwn(qualifiedJsdomRanges, frontendJsdom), 'Unreviewed jsdom version');
  const siblingRange = qualifiedJsdomRanges[frontendJsdom];
  assert.equal(coglatasPackageLock.packages['node_modules/jsdom']?.version, frontendJsdom);
  assert.match(coglatasPackageLock.packages['node_modules/jsdom']?.integrity ?? '', /^sha512-/u);
  assert.equal(coglatasPackageJson.devDependencies.jsdom, siblingRange);
  assert.equal(coglatasPackageLock.packages[''].devDependencies.jsdom, siblingRange);
});

void test('denies unreviewed nested Syncfusion 35.2.12 installers with a package-wide fallback', () => {
  for (const dependent of ['@syncfusion/ej2-angular-grids', '@syncfusion/ej2-angular-inputs']) {
    const nested = frontendPackageLock.packages[`node_modules/${dependent}/node_modules/@syncfusion/ej2-angular-base`];
    assert.equal(nested?.version, '35.2.12', `${dependent} must pin the newly proposed base version`);
    assert.equal(nested?.hasInstallScript, true, `${dependent} base script must remain observable`);
  }
  assert.equal(Object.hasOwn(packageJson.allowScripts, '@syncfusion/ej2-angular-base@35.2.15'), false,
    'the approved component patch must not independently authorize a base installer');
  assert.equal(packageJson.allowScripts['@syncfusion/ej2-angular-base'], false,
    'unreviewed Syncfusion base lifecycle scripts must not execute');
  assert.equal(packageJson.allowScripts['@syncfusion/ej2-angular-base@34.2.8'], true,
    'the existing reviewed v34 script must remain explicitly version-approved');
  assert.equal(Object.hasOwn(packageJson.allowScripts, '@syncfusion/ej2-angular-base@35.2.12'), false,
    'updated v35 version must not gain independent exact-version approval');
  assert.equal(Object.hasOwn(packageJson.allowScripts, '@syncfusion/ej2-angular-base@35.1.41'), false,
    'previous v35 version must not stay explicitly approved');
  assert.equal(Object.hasOwn(packageJson.allowScripts, '@syncfusion/ej2-angular-base@35.1.37'), false,
    'stale base version must not stay approved');
  assert.equal(Object.hasOwn(packageJson.allowScripts, '@syncfusion/ej2-angular-base@35.1.39'), false,
    'stale base version must not stay classified');
});

void test('pins the qualified Angular 22 CDK and sibling CLI/DevKit package integrity', () => {
  assert.equal(packageJson.dependencies['@angular/cdk'], '22.3.2');
  assert.equal(frontendPackageLock.packages[''].dependencies['@angular/cdk'], '22.3.2');
  assert.equal(frontendPackageLock.packages['node_modules/@angular/cdk'].version, '22.3.2');
  assert.match(frontendPackageLock.packages['node_modules/@angular/cdk'].integrity ?? '', /^sha512-/u);
  for (const [name, version] of Object.entries({
    '@angular-devkit/architect': '0.2203.0',
    '@angular-devkit/build-angular': '22.3.0',
    '@angular-devkit/core': '22.3.0',
    '@angular/build': '22.3.0',
    '@angular/cli': '22.3.0',
  })) {
    assert.equal(coglatasPackageJson.devDependencies[name], version);
    assert.equal(coglatasPackageLock.packages[''].devDependencies[name], version);
    const installed = coglatasPackageLock.packages[`node_modules/${name}`];
    assert.equal(installed?.version, version);
    assert.match(installed?.integrity ?? '', /^sha512-/u);
  }
});

void test('denies the Popups nested Syncfusion 35.2.12 base install script', () => {
  const node = frontendPackageLock.packages[
    'node_modules/@syncfusion/ej2-angular-popups/node_modules/@syncfusion/ej2-angular-base'
  ];
  assert.equal(node?.version, '35.2.12');
  assert.equal(node?.hasInstallScript, true);
  assert.equal(packageJson.allowScripts['@syncfusion/ej2-angular-base'], false);
});

test('keeps the sibling Storybook documentation workspace on Compodoc 2.x', () => {
  assert.equal(coglatasPackageJson.devDependencies['@compodoc/compodoc'], '^2.0.0');
  assert.equal(coglatasPackageLock.packages['node_modules/@compodoc/compodoc'].version, '2.0.0');
});

test('retains the Angular Storybook browser builder and zone.js runtime', () => {
  const { architect } = angularJson.projects.frontend;
  const browserTarget = architect['storybook-browser'];
  const storybookTarget = architect.storybook;
  const buildStorybookTarget = architect['build-storybook'];

  assert.equal(browserTarget.builder, '@angular-devkit/build-angular:browser');
  assert.deepEqual(browserTarget.options.polyfills, ['zone.js']);
  assert.equal(storybookTarget.options.browserTarget, 'frontend:storybook-browser');
  assert.equal(buildStorybookTarget.options.browserTarget, 'frontend:storybook-browser');
  assert.equal(storybookTarget.options.compodoc, false);
  assert.equal(buildStorybookTarget.options.compodoc, false);
});

test('retains Syncfusion license and theme sanitation gates', async () => {
  assert.match(packageJson.scripts['syncfusion:activate'], /require-syncfusion-license\.mjs/u);
  assert.match(packageJson.scripts['build-storybook'], /sanitize-syncfusion-theme-css\.mjs/u);

  const { assets } = angularJson.projects.frontend.architect.build.options,
    assetInputs = assets.map((asset) => typeof asset === 'string' ? asset : asset.input),
    requiredInputs = [
    'node_modules/@syncfusion/ej2-base/styles',
    'node_modules/@syncfusion/ej2-grids/styles',
    'node_modules/@syncfusion/ej2-treegrid/styles',
    'node_modules/@syncfusion/ej2-layouts/styles',
    'node_modules/@syncfusion/ej2-popups/styles',
    'node_modules/@syncfusion/ej2-gantt/styles',
  ];
  for (const requiredInput of requiredInputs) {
    assert.equal(assetInputs.includes(requiredInput), true, `${requiredInput} is missing from the production asset contract`);
  }
  await Promise.all(requiredInputs.map((requiredInput) =>
    assert.doesNotReject(
      access(new URL(`../${requiredInput}/material3.css`, import.meta.url)),
      `${requiredInput}/material3.css is missing from the installed Syncfusion package`,
    )
  ));
});

test('keeps the Angular 22 Vitest runner contract on the reviewed jsdom toolchain', () => {
  const testTarget = angularJson.projects.frontend.architect.test;

  assert.equal(testTarget.builder, '@angular/build:unit-test');
  assert.equal(testTarget.options.runnerConfig, 'vitest.config.ts');
});
