const { createHash } = require('node:crypto');
const { readFileSync, lstatSync, writeFileSync } = require('node:fs');
const { basename } = require('node:path');
const { compareVersions, git, versionPattern } = require('./version.cjs');

const [repository, version, notesPath, assetPath, outputPath] = process.argv.slice(2);
if (!/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repository) || !versionPattern.test(version)) {
  throw new Error('Invalid release repository or version.');
}
const asset = 'Parley.Core.' + version + '.nupkg';
const stat = lstatSync(assetPath);
if (basename(assetPath) !== asset || !stat.isFile() || stat.size === 0) throw new Error('Missing or invalid NuGet package.');
const notes = readFileSync(notesPath, 'utf8').trim();
if (!notes) throw new Error('Missing changelog notes.');
const base = 'https://github.com/' + repository;
const previous = git('tag', '--merged', 'HEAD', '--sort=-version:refname').split('\n')
  .find(tag => versionPattern.test(tag) && compareVersions(tag, version) < 0);
const hash = createHash('sha256').update(readFileSync(assetPath)).digest('hex');
const body = [
  '## Stable · Parley Core ' + version,
  '',
  'Parley Core library for .NET Standard 2.1 hosts.',
  '',
  '## Download',
  '',
  '| Package | Download |',
  '| --- | --- |',
  '| NuGet package | [' + asset + '](' + base + '/releases/download/' + version + '/' + asset + ') |',
  '',
  'To consume the release, add the downloaded package to a local NuGet source and reference this version in your project.',
  '',
  '## SHA-256',
  '',
  '```text',
  hash + '  ' + asset,
  '```',
  '',
  '## Changelog',
  '',
  notes,
];
if (previous) body.push('', '**Full comparison:** [' + previous + '...' + version + '](' + base + '/compare/' + previous + '...' + version + ')');
writeFileSync(outputPath, body.join('\n') + '\n');
