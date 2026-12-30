const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { createHash } = require('node:crypto');
const { mkdtempSync, readFileSync, rmSync, writeFileSync } = require('node:fs');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { test } = require('node:test');

const versionTool = join(__dirname, '../../.github/release-tools/version.cjs');
const notesTool = join(__dirname, '../../.github/release-tools/notes.cjs');
const entry = '## [1.2.3] - 2026-12-29\n\n### Fixed\n\n- Corrected behavior.';

function fixture(t, changelog = entry) {
  const cwd = mkdtempSync(join(tmpdir(), 'core-release-notes-'));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  const read = name => readFileSync(join(cwd, name), 'utf8');
  const write = (name, value) => writeFileSync(join(cwd, name), value);
  const run = (command, ...args) => execFileSync(command, args, {cwd, encoding: 'utf8', stdio: 'pipe'}).trim();
  const git = (...args) => run('git', ...args);
  write('CHANGELOG.md', changelog);
  write('Directory.Build.props', '<Project><PropertyGroup><Version>1.2.2</Version></PropertyGroup></Project>');
  git('init', '-q');
  git('add', '.');
  git('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'initial');
  return { cwd, read, write, git, version: (mode, ref = '') => run(process.execPath, versionTool, mode, ref, 'selected.md'),
    notes: (asset = 'Parley.Core.1.2.3.nupkg') => run(process.execPath, notesTool, 'Owner/Core', '1.2.3', 'selected.md', asset, 'notes.md') };
}

test('changelog controls branch version and exact selected notes; packaged bytes control hash', t => {
  const f = fixture(t, entry + '\n\n```md\n## literal heading\n```\n\n## [1.2.2] - 2026-12-28\n- Old');
  f.git('tag', '1.2.2');
  assert.equal(f.version('start'), '1.2.3');
  assert.equal(f.version('start'), '1.2.3');
  assert.equal(f.version('stable', 'release/1.2.3'), '1.2.3');
  assert.equal(f.read('selected.md'), '### Fixed\n\n- Corrected behavior.\n\n```md\n## literal heading\n```\n');
  const asset = 'Parley.Core.1.2.3.nupkg';
  f.write(asset, 'fixture package');
  f.notes();
  const notes = f.read('notes.md');
  assert.match(notes, /releases\/download\/1\.2\.3\/Parley\.Core\.1\.2\.3\.nupkg/);
  assert.ok(notes.includes(createHash('sha256').update('fixture package').digest('hex') + '  ' + asset));
  assert.match(notes, /compare\/1\.2\.2\.\.\.1\.2\.3/);
  assert.ok(!notes.includes('- Old'));
  f.notes();
  assert.equal(f.read('notes.md'), notes);
  f.write(asset, '');
  assert.throws(() => f.notes(), /Invalid|invalid/);
  assert.throws(() => f.notes('missing.nupkg'));
});

test('reject invalid dates, empty or duplicated entries, downgrade and conflicting tags/branch', t => {
  for (const value of ['', entry.replace('12-29', '02-30'), entry + '\n\n' + entry, entry.replace('- Corrected behavior.', '<!-- hidden -->'),
    '## [Unreleased]\n- unfinished\n' + entry, entry.replace('1.2.3', '1.2.1')]) {
    const f = fixture(t, value);
    assert.throws(() => f.version('start'), /CHANGELOG.md/);
  }
  const f = fixture(t);
  f.version('start');
  assert.throws(() => f.version('validate', 'release/1.2.2'), /branch/);
  f.git('tag', '1.2.3');
  assert.throws(() => f.version('start'), /already exists/);
  assert.equal(f.version('stable', 'hotfix/1.2.3'), '1.2.3');
});

test('publish entrypoint refreshes draft notes, verifies uploaded bytes and never rewrites a published release', t => {
  const { cpSync, mkdirSync } = require('node:fs');
  const f = fixture(t);
  // Simulate the exact publish step against a local GitHub CLI fixture.
  const root = join(__dirname, '../..');
  const cwd = f.cwd;
  const ghDir = join(cwd, 'mock-bin');
  mkdirSync(ghDir);
  mkdirSync(join(cwd, 'dist'));
  mkdirSync(join(cwd,'published-assets'));
  cpSync(join(root, '.github'), join(cwd, '.github'), {recursive:true});
  const asset = 'Parley.Core.1.2.3.nupkg';
  const content = 'package bytes';
  f.write('dist/' + asset, content);
  f.version('start');
  f.write('dist/changelog.md', f.read('selected.md'));
  mkdirSync(join(cwd,'runner-temp'));
  const sha = f.git('rev-parse','HEAD');
  const statePath = join(cwd, 'state.json');
  const callPath = join(cwd, 'calls.jsonl');
  writeFileSync(join(ghDir,'gh'), '#!/usr/bin/env node\n' + `
const fs = require('node:fs');
const path = require('node:path');
const {createHash} = require('node:crypto');
const args = process.argv.slice(2);
const state = JSON.parse(fs.readFileSync(process.env.STATE,'utf8'));
fs.appendFileSync(process.env.CALLS,JSON.stringify(args)+'\\n');
const get = key => args[args.indexOf(key)+1];
if (args[0] === 'api') {
  if (state.isDraft) { console.error('(HTTP 404)'); process.exit(1); }
  console.log(process.env.SHA); process.exit(0);
}
if (args[1] === 'view') {
  console.log(JSON.stringify(state)); process.exit(0);
}
if (args[1] === 'edit') {
  if (args.includes('--title')) state.name = get('--title');
  if (args.includes('--prerelease=false')) state.isPrerelease = false;
  if (args.includes('--notes-file')) state.body = fs.readFileSync(get('--notes-file'),'utf8');
  if (args.includes('--draft=false')) state.isDraft = false;
}
if (args[1] === 'download') {
  fs.copyFileSync('published-assets/'+get('--pattern'),path.join(get('--dir'),get('--pattern'))); process.exit(0);
}
if (args[1] === 'upload') {
  const file = args[3];
  const bytes = fs.readFileSync(file);
  fs.writeFileSync('published-assets/'+path.basename(file),bytes);
  state.assets = [{name:path.basename(file),size:bytes.length,digest:'sha256:'+createHash('sha256').update(bytes).digest('hex')}];
}
fs.writeFileSync(process.env.STATE,JSON.stringify(state));
`, {mode:0o755});
  f.write('state.json', JSON.stringify({isDraft:true,isPrerelease:true,name:'stale title',targetCommitish:sha,body:'stale notes',assets:[]}));
  f.write('calls.jsonl','');
  const workflow = readFileSync(join(root,'.github/workflows/release.yml'),'utf8');
  const body = /      - name: Publish GitHub Release\n        run: \|\n([^]*?)\n        env:/.exec(workflow)[1].split('\n').map(line => line.slice(10)).join('\n');
  const env = {...process.env, PATH:ghDir + ':' + process.env.PATH, STATE:statePath, CALLS:callPath,
    SHA:sha, VERSION:'1.2.3', GITHUB_REPOSITORY:'Owner/Core', HEAD_REF:'hotfix/1.2.3', RUNNER_TEMP:join(cwd,'runner-temp')};
  const publish = () => execFileSync('bash',['-e','-c',body],{cwd,env,encoding:'utf8',stdio:'pipe'});
  publish();
  const done = JSON.parse(f.read('state.json'));
  assert.equal(done.isDraft,false);
  assert.equal(done.isPrerelease,false);
  assert.equal(done.name,'1.2.3');
  assert.match(done.body,/Corrected behavior/);
  assert.doesNotMatch(done.body,/stale notes/);
  assert.match(done.body,/## Download/);
  f.write('dist/'+asset,'valid newly built package with different bytes');
  f.write('calls.jsonl','');
  publish();
  const calls = f.read('calls.jsonl').trim().split('\n').map(JSON.parse);
  assert.ok(calls.every(args => !['edit','upload','create'].includes(args[1])));
  assert.equal(f.read('state.json'), JSON.stringify(done));
  f.write('state.json', JSON.stringify({...done,assets:[{...done.assets[0],digest:undefined}]}));
  f.write('calls.jsonl','');
  publish();
  assert.match(f.read('calls.jsonl'), /download/);
  f.write('state.json', JSON.stringify({...done,assets:[{...done.assets[0],digest:'sha256:'+'0'.repeat(64)}]}));
  assert.throws(publish,/digest differs/);
  f.write('state.json', JSON.stringify({...done,body:done.body.replace('Corrected behavior','Changed behavior')}));
  assert.throws(publish,/description differs/);
  f.write('state.json', JSON.stringify({...done,body:done.body.replace('releases/download/','releases/invalid/')}));
  assert.throws(publish,/description differs/);
  f.write('state.json', JSON.stringify({...done,isPrerelease:true}));
  assert.throws(publish,/does not match/);
  f.write('state.json', JSON.stringify({...done,name:'incorrect'}));
  assert.throws(publish,/title, state/);
});
