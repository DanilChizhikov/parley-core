const { execFileSync } = require('node:child_process');
const { readFileSync, writeFileSync } = require('node:fs');

const versionPattern = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;

function git(...args) {
  return execFileSync('git', args, { encoding: 'utf8' }).trim();
}

function compareVersions(left, right) {
  const a = left.split('.').map(BigInt);
  const b = right.split('.').map(BigInt);
  for (let i = 0; i < 3; i++) {
    if (a[i] !== b[i]) return a[i] < b[i] ? -1 : 1;
  }
  return 0;
}

function readRelease() {
  const sections = [];
  let current;
  let fence;
  for (const line of readFileSync('CHANGELOG.md', 'utf8').split(/\r?\n/)) {
    const marker = /^ {0,3}(`{3,}|~{3,})(.*)$/.exec(line);
    if (fence) {
      if (marker && marker[1][0] === fence[0] && marker[1].length >= fence.length && !marker[2].trim()) fence = undefined;
    } else if (marker) {
      fence = marker[1];
    } else if (/^##[ \t]+/.test(line)) {
      current = { heading: line.slice(2).trim(), lines: [] };
      sections.push(current);
      continue;
    }
    current?.lines.push(line);
  }
  const hasNotes = notes => notes.replace(/<!--[^]*?-->/g, '').split('\n')
    .some(line => !line.trimStart().startsWith('#') && /[^\s*_=~`-]/.test(line));
  const seen = new Set();
  let release;
  for (const [index, { heading, lines }] of sections.entries()) {
    const notes = lines.join('\n').trim();
    if (index === 0 && (heading === '[Unreleased]' || heading === 'Unreleased')) {
      if (hasNotes(notes)) throw new Error('Move Unreleased notes into a dated release entry in CHANGELOG.md.');
      continue;
    }
    const match = /^\[([^\]]+)\] - (\d{4}-\d{2}-\d{2})$/.exec(heading);
    if (!match || !versionPattern.test(match[1]) || !Number.isFinite(Date.parse(match[2])) ||
        new Date(match[2]).toISOString().slice(0, 10) !== match[2]) {
      throw new Error('CHANGELOG.md requires ## [X.Y.Z] - YYYY-MM-DD headings.');
    }
    if (seen.has(match[1])) throw new Error('Duplicate version in CHANGELOG.md: ' + match[1]);
    seen.add(match[1]);
    release ??= { version: match[1], notes };
  }
  if (!release || !hasNotes(release.notes)) throw new Error('Newest CHANGELOG.md entry must contain release notes.');
  return release;
}

function resolveVersion(mode, ref, notesPath) {
  const { version, notes } = readRelease();
  if (!['start', 'validate', 'stable'].includes(mode)) throw new Error('Invalid release mode.');
  if (mode !== 'start' && ref !== 'release/' + version && ref !== 'hotfix/' + version) {
    throw new Error('Release branch must match CHANGELOG.md version ' + version);
  }
  if (git('tag', '--list', version) &&
      (mode !== 'stable' || git('rev-parse', 'refs/tags/' + version + '^{commit}') !== git('rev-parse', 'HEAD'))) {
    throw new Error('Tag ' + version + ' already exists.');
  }
  const path = 'Directory.Build.props';
  const props = readFileSync(path, 'utf8');
  const tags = [...props.matchAll(/<Version>([^<]*)<\/Version>/g)];
  const current = tags[0]?.[1];
  if (tags.length !== 1 || !versionPattern.test(current) || (mode !== 'start' && current !== version)) {
    throw new Error('Expected one matching Version in Directory.Build.props.');
  }
  if (compareVersions(version, current) < 0) throw new Error('Newest CHANGELOG.md version is lower than Directory.Build.props.');
  if (mode === 'start') writeFileSync(path, props.replace(tags[0][0], '<Version>' + version + '</Version>'));
  if (notesPath) writeFileSync(notesPath, notes + '\n');
  return version;
}

if (require.main === module) console.log(resolveVersion(...process.argv.slice(2)));
module.exports = { compareVersions, git, versionPattern };
