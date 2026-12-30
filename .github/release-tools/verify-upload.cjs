const { createHash } = require('node:crypto');
const { execFileSync } = require('node:child_process');
const { createReadStream, lstatSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } = require('node:fs');
const { basename, dirname, join } = require('node:path');
const { tmpdir } = require('node:os');

async function hash(path) {
  const digest = createHash('sha256');
  for await (const chunk of createReadStream(path)) digest.update(chunk);
  return digest.digest('hex');
}

async function verify(repository, tag, notesPath, ...paths) {
  if (!/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repository) || !/^[0-9]+\.[0-9]+\.[0-9]+(?:-beta\.[0-9]+)?$/.test(tag)) {
    throw new Error('Invalid release repository or tag.');
  }
  const gh = (...args) => execFileSync('gh', ['release', ...args, '--repo', repository], {encoding:'utf8'});
  const release = JSON.parse(gh('view', tag, '--json', 'assets,body,isDraft,isPrerelease,name,targetCommitish'));
  const published = notesPath === '--published';
  const recovered = published ? paths.shift() : undefined;
  const expectedPrerelease = tag.includes('-beta.');
  if (release.isDraft === published || release.name !== tag || release.isPrerelease !== expectedPrerelease ||
      (!published && release.targetCommitish !== process.env.SHA)) {
    throw new Error('Release title, state, channel or draft target differs.');
  }
  const local = new Map();
  for (const path of paths) {
    const name = basename(path);
    const stat = lstatSync(path);
    if (!/^[A-Za-z0-9._-]+$/.test(name) || local.has(name) || !stat.isFile() || !stat.size) {
      throw new Error('Invalid local asset: ' + name);
    }
    local.set(name, {path, size:stat.size});
  }
  if (!local.size || release.assets.length !== local.size ||
      new Set(release.assets.map(asset => asset.name)).size !== local.size) {
    throw new Error('Uploaded asset inventory differs.');
  }
  if (published) {
    if (typeof release.body !== 'string' || !release.body.trim()) throw new Error('Published release has no description.');
    mkdirSync(recovered);
    for (const asset of release.assets) {
      const file = local.get(asset.name);
      if (!file || !Number.isSafeInteger(asset.size) || asset.size <= 0) throw new Error('Published asset inventory differs.');
      const folder = dirname(file.path);
      if (!/^dist(?:\/[A-Za-z0-9_-]+)*$/.test(folder)) throw new Error('Invalid staging directory: ' + folder);
      const target = join(recovered, folder);
      mkdirSync(target, {recursive:true});
      gh('download', tag, '--pattern', asset.name, '--dir', target);
      const downloaded = join(target, asset.name);
      const stat = lstatSync(downloaded);
      if (!stat.isFile() || stat.size !== asset.size) throw new Error('Downloaded asset size differs: ' + asset.name);
      if (asset.digest && asset.digest !== 'sha256:' + await hash(downloaded)) {
        throw new Error('Downloaded asset digest differs: ' + asset.name);
      }
    }
    writeFileSync(join(recovered, 'body.md'), release.body.trimEnd() + '\n');
    return;
  }
  if ((release.body ?? '').trimEnd() !== readFileSync(notesPath, 'utf8').trimEnd()) {
    throw new Error('Uploaded release notes differ.');
  }
  const missing = [];
  for (const asset of release.assets) {
    const file = local.get(asset.name);
    if (!file || file.size !== asset.size) throw new Error('Uploaded asset differs: ' + asset.name);
    const expected = await hash(file.path);
    if (asset.digest) {
      if (asset.digest !== 'sha256:' + expected) throw new Error('Uploaded asset digest differs: ' + asset.name);
    } else {
      missing.push([asset.name, expected]);
    }
  }
  if (missing.length) {
    const dir = mkdtempSync(join(tmpdir(), 'parley-release-verify-'));
    try {
      for (const [name, expected] of missing) {
        gh('download', tag, '--pattern', name, '--dir', dir);
        if (await hash(join(dir, name)) !== expected) throw new Error('Downloaded asset digest differs: ' + name);
      }
    } finally {
      rmSync(dir, {recursive:true, force:true});
    }
  }
}

verify(...process.argv.slice(2)).catch(error => { console.error(error.message); process.exitCode = 1; });
