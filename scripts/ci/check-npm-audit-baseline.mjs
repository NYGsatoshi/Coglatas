import { readdir, readFile } from 'node:fs/promises';
import path from 'node:path';

const [reportDir, baselinePath, inventoryPath] = process.argv.slice(2);
if (!reportDir || !baselinePath || !inventoryPath) {
  console.error('Usage: node check-npm-audit-baseline.mjs <report-dir> <baseline.json> <scope-inventory>');
  process.exit(2);
}

const baselineDocument = JSON.parse(await readFile(baselinePath, 'utf8'));
if (baselineDocument.version !== 1 || !Array.isArray(baselineDocument.findings)) {
  throw new Error('npm audit baseline must have version=1 and a findings array.');
}

const inventory = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true })
  .decode(await readFile(inventoryPath));
const scopes = inventory.slice(0, -1).split('\0').map(scope => scope.replace(/^\.\//u, ''));
if (!inventory.endsWith('\0') || scopes.includes('') || new Set(scopes).size !== scopes.length) {
  throw new Error('npm audit scope inventory must contain unique, nonempty NUL-terminated scopes.');
}

const expectedFiles = scopes.map((_, index) => `${index}.json`);
const reports = await readdir(reportDir, { withFileTypes: true });
const regularFiles = new Set(reports.filter(entry => entry.isFile()).map(entry => entry.name));
if (reports.length !== expectedFiles.length || expectedFiles.some(file => !regularFiles.has(file))) {
  throw new Error('npm audit reports must match the scope inventory exactly.');
}

const actual = [];
for (const [index, file] of expectedFiles.entries()) {
  const report = JSON.parse(await readFile(path.join(reportDir, file), 'utf8'));
  const reportKey = scopes[index];
  validateAuditReport(report, `${file} (scope: ${reportKey})`);
  for (const [packageName, entry] of Object.entries(report.vulnerabilities)) {
    if (!['high', 'critical'].includes(entry.severity)) {
      continue;
    }
    actual.push(normalizeFinding({
      report: reportKey,
      package: packageName,
      severity: entry.severity,
      via: normalizeVia(entry.via ?? [])
    }));
  }
}

const baseline = baselineDocument.findings.map(normalizeFinding);
const actualByKey = new Map(actual.map(item => [findingKey(item), item]));
const baselineByKey = new Map(baseline.map(item => [findingKey(item), item]));

const unreviewed = [...actualByKey.entries()]
  .filter(([key]) => !baselineByKey.has(key))
  .map(([, item]) => item);
const stale = [...baselineByKey.entries()]
  .filter(([key]) => !actualByKey.has(key))
  .map(([, item]) => item);

console.log(`npm audit High/Critical findings: actual=${actual.length}, baseline=${baseline.length}`);

for (const finding of unreviewed) {
  console.error(`::error::Unreviewed npm audit finding: ${formatFinding(finding)}`);
}
for (const finding of stale) {
  process.stderr.write(`::warning::Reviewed npm audit baseline entry is not currently reported: ${formatFinding(finding)}\n`);
}

if (unreviewed.length > 0) {
  console.error('Update dependencies first, then update the reviewed baseline only for intentionally accepted residual risk.');
  process.exit(1);
}

if (stale.length > 0) {
  console.log(
    `npm audit baseline retains ${stale.length} reviewed finding(s) not currently reported; ` +
    'this does not suppress any current High/Critical finding.'
  );
}

console.log('All currently reported npm audit High/Critical findings are covered by the reviewed baseline.');

function validateAuditReport(report, file) {
  function requireEvidence(condition) {
    if (!condition) {
      throw new Error(`Invalid npm audit report: ${file}; complete npm v2 vulnerability evidence is required.`);
    }
  }

  function isRecord(value) {
    return value !== null && typeof value === 'object' && !Array.isArray(value);
  }

  requireEvidence(isRecord(report));
  requireEvidence(report.auditReportVersion === 2 && !Object.hasOwn(report, 'error'));
  requireEvidence(isRecord(report.vulnerabilities) && isRecord(report.metadata));
  const counts = report.metadata.vulnerabilities;
  requireEvidence(isRecord(counts));
  const severities = ['info', 'low', 'moderate', 'high', 'critical'];
  const observed = Object.fromEntries(severities.map(severity => [severity, 0]));
  for (const severity of [...severities, 'total']) {
    requireEvidence(Number.isSafeInteger(counts[severity]) && counts[severity] >= 0);
  }

  for (const [packageName, entry] of Object.entries(report.vulnerabilities)) {
    requireEvidence(packageName.length > 0 && isRecord(entry));
    requireEvidence(severities.includes(entry.severity));
    requireEvidence(Array.isArray(entry.via) && entry.via.length > 0);
    for (const via of entry.via) {
      requireEvidence(
        (typeof via === 'string' && via.length > 0) ||
        (isRecord(via) && Number.isSafeInteger(via.source) && via.source > 0),
      );
    }
    observed[entry.severity] += 1;
  }

  for (const severity of severities) {
    requireEvidence(counts[severity] === observed[severity]);
  }
  requireEvidence(counts.total === Object.keys(report.vulnerabilities).length);
}

function normalizeFinding(finding) {
  if (!finding || typeof finding !== 'object') {
    throw new Error('Invalid npm audit baseline finding.');
  }
  const report = requiredString(finding.report, 'report');
  const packageName = requiredString(finding.package, 'package');
  const severity = requiredString(finding.severity, 'severity');
  if (!['high', 'critical'].includes(severity)) {
    throw new Error(`Baseline severity must be high or critical: ${severity}`);
  }
  const via = Array.isArray(finding.via)
    ? [...new Set(finding.via.map(value => requiredString(value, 'via')))].sort()
    : [];
  return { report, package: packageName, severity, via };
}

function normalizeVia(via) {
  return [...new Set(via.map(item => {
    if (typeof item === 'string') {
      return `dependency:${item}`;
    }
    if (item && typeof item === 'object') {
      if (item.source !== undefined && item.source !== null) {
        return `advisory:${String(item.source)}`;
      }
      if (typeof item.url === 'string' && item.url.length > 0) {
        return `url:${item.url}`;
      }
      if (typeof item.title === 'string' && item.title.length > 0) {
        return `title:${item.title}`;
      }
    }
    return 'unknown';
  }))].sort();
}

function findingKey(finding) {
  return JSON.stringify([finding.report, finding.package, finding.severity, finding.via]);
}

function formatFinding(finding) {
  return `${finding.report}:${finding.package}:${finding.severity}:via=${finding.via.join(',')}`;
}

function requiredString(value, label) {
  if (typeof value !== 'string' || value.length === 0) {
    throw new Error(`npm audit baseline ${label} must be a non-empty string.`);
  }
  return value;
}
