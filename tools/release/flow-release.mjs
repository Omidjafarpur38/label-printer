#!/usr/bin/env node
// Release tool for Flow Print under the owner's flow-release/1 contract (Ed25519, canonical manifest, detached artifact signature).
// Signing happens here, in CI, with node:crypto; the shipped program only verifies (Core/Updates/FlowRelease.cs).
//
//   node tools/release/flow-release.mjs keygen --private-out <pem> --public-out <pem>
//   RELEASE_ED25519_PRIVATE_KEY_PEM_FLOWPRINTER_<CHANNEL>="$(cat key.pem)" \
//     node tools/release/flow-release.mjs build --channel beta|stable --version <v> --installer <exe> --out <dir> [--revoke v1,v2] [--min-host <v>] [--published YYYY-MM-DD]
//   node tools/release/flow-release.mjs verify --dir <dir> --anchor <public.pem> --channel beta|stable [--artifacts <dir, default --dir>] [--installed <v>] [--url https://…]
//
// Never pass a private key on the command line or print it. The private key is read only from the environment variable named above.
import { createHash, createPrivateKey, createPublicKey, generateKeyPairSync, sign, verify } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

export const PRODUCT = 'flowprinter';
export const ARCH = 'win-x64';
const CHANNELS = ['beta', 'stable'];
const SEMVER = /^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?$/;
const installerName = (v) => `LabelPrinterAgent-${v}-win-x64-setup.exe`; // stable file name: see docs/flow-print/migration.md
const manifestName = (ch) => `flowprinter-${ch}-manifest.json`;

export const canonical = (v) => Array.isArray(v) ? `[${v.map(canonical).join(',')}]`
  : v && typeof v === 'object' ? `{${Object.keys(v).sort().map((k) => `${JSON.stringify(k)}:${canonical(v[k])}`).join(',')}}` : JSON.stringify(v);
const sha256 = (b) => createHash('sha256').update(b).digest('hex');
export const fingerprint = (pub) => sha256(pub.export({ type: 'spki', format: 'der' }));
const cmp = (a, b) => { const x = SEMVER.exec(a), y = SEMVER.exec(b); for (let i = 1; i <= 3; i++) if (+x[i] !== +y[i]) return +x[i] < +y[i] ? -1 : 1; if (x[4] === y[4]) return 0; if (!x[4]) return 1; if (!y[4]) return -1; return x[4] < y[4] ? -1 : 1; };
class Fail extends Error { constructor(code) { super(code); this.code = code; } }
const arg = (a, n) => { const i = a.indexOf(n); return i >= 0 && i + 1 < a.length ? a[i + 1] : undefined; };
const die = (m) => { console.error(m); process.exit(1); };

/** Contract §4, same order and codes as the reference verifier and the in-program FlowRelease.VerifyManifest. */
export function verifyRelease({ bodyText, sigB64, anchors, channel, installed, url, files, allowDowngrade = false }) {
  if (url && !/^https:\/\//i.test(url)) throw new Fail('TLS_REQUIRED');
  const sig = Buffer.from(String(sigB64).trim(), 'base64');
  const good = anchors.find((k) => { try { return verify(null, Buffer.from(bodyText, 'utf8'), k, sig); } catch { return false; } });
  if (!good) throw new Fail('BAD_SIGNATURE');
  let m; try { m = JSON.parse(bodyText); } catch { throw new Fail('BAD_MANIFEST'); }
  if (canonical(m) !== bodyText || m.schema !== 1) throw new Fail('BAD_MANIFEST');
  if (m.product !== PRODUCT) throw new Fail('WRONG_PRODUCT');
  if (m.channel !== channel) throw new Fail('WRONG_CHANNEL');
  if (m.arch !== ARCH) throw new Fail('WRONG_ARCH');
  if (m.keyId && m.keyId !== fingerprint(good)) throw new Fail('KEY_ID_MISMATCH');
  if (!SEMVER.test(m.version)) throw new Fail('BAD_MANIFEST');
  if ((m.revokedVersions || []).includes(m.version)) throw new Fail('REVOKED');
  if (installed && cmp(m.version, installed) < 0 && !allowDowngrade) throw new Fail('DOWNGRADE');
  for (const a of m.artifacts) {
    const buf = files.get(a.name);
    if (!buf) throw new Fail('MISSING_ARTIFACT');
    if (buf.length !== a.size) throw new Fail('BAD_SIZE');
    if (sha256(buf) !== a.sha256) throw new Fail('BAD_CHECKSUM');
    const asig = files.get(a.name + '.sig');
    if (!asig || !verify(null, buf, good, Buffer.from(asig.toString().trim(), 'base64'))) throw new Fail('BAD_ARTIFACT_SIGNATURE');
  }
  return m;
}

function main(argv) {
  const [cmd, ...rest] = argv;
  if (cmd === 'keygen') {
    const priv = arg(rest, '--private-out'), pub = arg(rest, '--public-out');
    if (!priv || !pub) die('--private-out and --public-out are required');
    if (existsSync(priv) || existsSync(pub)) die('refusing to overwrite an existing key file');
    const { privateKey, publicKey } = generateKeyPairSync('ed25519');
    writeFileSync(priv, privateKey.export({ type: 'pkcs8', format: 'pem' }), { mode: 0o600 });
    writeFileSync(pub, publicKey.export({ type: 'spki', format: 'pem' }));
    console.log('private key written to', priv, '(store it only as a CI secret, then delete the file)');
    console.log('fingerprint', fingerprint(publicKey));
    console.log('SPKI base64 for TrustedKeys:', publicKey.export({ type: 'spki', format: 'der' }).toString('base64'));
    return;
  }
  if (cmd === 'build') {
    const channel = arg(rest, '--channel'), version = arg(rest, '--version'), installer = arg(rest, '--installer'), out = arg(rest, '--out');
    if (!CHANNELS.includes(channel)) die('--channel must be beta or stable');
    if (!SEMVER.test(version || '')) die('bad --version');
    if (!installer || !out) die('--installer and --out are required');
    if (path.basename(installer) !== installerName(version)) die('installer file name must be ' + installerName(version));
    const pem = process.env[`RELEASE_ED25519_PRIVATE_KEY_PEM_FLOWPRINTER_${channel.toUpperCase()}`];
    if (!pem) die(`RELEASE_ED25519_PRIVATE_KEY_PEM_FLOWPRINTER_${channel.toUpperCase()} is not set`);
    const priv = createPrivateKey(pem), pub = createPublicKey(priv);
    const bytes = readFileSync(installer);
    const revoked = (arg(rest, '--revoke') || '').split(',').map((s) => s.trim()).filter(Boolean);
    if (revoked.some((v) => !SEMVER.test(v))) die('--revoke takes versions');
    const manifest = {
      arch: ARCH, artifacts: [{ name: path.basename(installer), sha256: sha256(bytes), size: bytes.length }], channel, keyId: fingerprint(pub),
      minHostVersion: arg(rest, '--min-host') ?? null, product: PRODUCT, publishedAt: arg(rest, '--published') || new Date().toISOString().slice(0, 10),
      revokedVersions: revoked, schema: 1, version,
    };
    const body = canonical(manifest);
    mkdirSync(out, { recursive: true });
    const base = path.basename(installer);
    writeFileSync(path.join(out, manifestName(channel)), body);
    writeFileSync(path.join(out, manifestName(channel) + '.sig'), sign(null, Buffer.from(body), priv).toString('base64') + '\n');
    writeFileSync(path.join(out, base + '.sig'), sign(null, bytes, priv).toString('base64') + '\n');
    // Website entry for the release manager. No approval and active:false on purpose: only the owner approves (contract WEBSITE-METADATA.md).
    const entry = {
      id: 'flowprinter-win-x64', product: PRODUCT, version, channel, arch: ARCH, filename: base, url: `/downloads/${base}`, sizeBytes: bytes.length, sha256: sha256(bytes),
      manifestUrl: `/downloads/${manifestName(channel)}`, signatureUrl: `/downloads/${manifestName(channel)}.sig`, keyFingerprint: fingerprint(pub), authenticode: 'none',
      publishedAt: manifest.publishedAt, active: false,
    };
    writeFileSync(path.join(out, 'website-entry.json'), JSON.stringify(entry, null, 2) + '\n');
    // self-check with the public half only, reading back the files that were written
    const files = new Map([[base, bytes], [base + '.sig', readFileSync(path.join(out, base + '.sig'))]]);
    verifyRelease({ bodyText: readFileSync(path.join(out, manifestName(channel)), 'utf8'), sigB64: readFileSync(path.join(out, manifestName(channel) + '.sig'), 'utf8'), anchors: [pub], channel, files });
    console.log(`signed ${base}\n  size ${bytes.length}\n  sha256 ${sha256(bytes)}\n  key ${fingerprint(pub)}\n  files in ${out}`);
    return;
  }
  if (cmd === 'verify') {
    const dir = arg(rest, '--dir'), anchor = arg(rest, '--anchor'), channel = arg(rest, '--channel');
    if (!dir || !anchor || !CHANNELS.includes(channel)) die('--dir, --anchor and --channel are required');
    const adir = arg(rest, '--artifacts') || dir;
    if (!existsSync(path.join(dir, manifestName(channel)))) { console.error('REFUSED MISSING_MANIFEST (' + manifestName(channel) + ' not found)'); process.exit(1); }
    const bodyText = readFileSync(path.join(dir, manifestName(channel)), 'utf8');
    let m; try { m = JSON.parse(bodyText); } catch { console.error('REFUSED BAD_MANIFEST'); process.exit(1); }
    const files = new Map();
    for (const a of m.artifacts || []) for (const n of [a.name, a.name + '.sig']) for (const d of [adir, dir]) if (!files.has(n) && existsSync(path.join(d, n))) files.set(n, readFileSync(path.join(d, n)));
    try {
      verifyRelease({ bodyText, sigB64: readFileSync(path.join(dir, manifestName(channel) + '.sig'), 'utf8'), anchors: [createPublicKey(readFileSync(anchor))], channel, installed: arg(rest, '--installed'), url: arg(rest, '--url') || 'https://verify.invalid/', files });
      console.log('OK', m.version);
    } catch (e) { if (!(e instanceof Fail)) throw e; console.error('REFUSED', e.code); process.exit(1); }
    return;
  }
  die('usage: keygen | build | verify');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main(process.argv.slice(2));
