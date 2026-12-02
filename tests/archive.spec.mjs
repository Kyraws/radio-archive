import { expect, test } from '@playwright/test';
import { execFile, spawn } from 'node:child_process';
import { once } from 'node:events';
import { appendFile, copyFile, link, mkdir, mkdtemp, open, readFile, rename, rm, symlink, writeFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const exec = promisify(execFile);
const fixture = fileURLToPath(new URL('./fixtures/tone.mp3', import.meta.url));
const aac = fileURLToPath(new URL('./fixtures/tone.aac', import.meta.url));
const dotnet = process.env.RADIO_DOTNET || 'dotnet';
const dll = resolve(process.env.RADIO_APP_DLL || 'src/RadioArchive/bin/Debug/net10.0-windows/RadioArchive.dll');
const greek = '##.Ράδιο & Φίλοι_2026-12-01_235955.mp3';
const station = 'Ράδιο & Φίλοι';

async function setup(use) {
  const home = await mkdtemp(join(tmpdir(), 'radio-archive-test-'));
  const album = join(home, 'recordings');
  const nested = join(album, 'Αθήνα', 'Νύχτα');
  const mp3 = join(nested, greek);
  const config = join(home, 'config.json');
  const socket = createServer();
  socket.listen(0, '127.0.0.1');
  await once(socket, 'listening');
  const { port } = socket.address();
  await new Promise(resolve => socket.close(resolve));
  const origin = 'http://127.0.0.1:' + port;
  const command = (...args) => exec(dotnet, [dll, args[0], config, ...args.slice(1)], { windowsHide: true });
  let server;
  let logs = '';
  try {
    await mkdir(nested, { recursive: true });
    await copyFile(fixture, mp3);
    await writeFile(config, JSON.stringify({
      recordingDirectory: album, port, scanSeconds: 1, quietMinutes: 0.035,
      shows: [{ station, day: 'Tuesday', start: '23:50', end: '00:20', show: 'Μεσάνυχτα' }]
    }));
    server = spawn(dotnet, [dll, 'serve', config], { windowsHide: true });
    const exited = once(server, 'exit');
    exited.catch(error => { logs = String(error); });
    for (const stream of [server.stdout, server.stderr]) {
      stream.on('data', chunk => { logs = (logs + chunk).slice(-6000); });
    }
    const library = async (query = '') => (await fetch(origin + '/api/library' + query)).json();
    const review = async () => {
      try {
        return JSON.parse(await readFile(join(home, 'state', 'review.json'), 'utf8'));
      } catch (error) {
        if (error.code === 'ENOENT') return [];
        throw error;
      }
    };
    const ready = async name => {
      const read = async () => (await review()).find(item => item.relative.endsWith(name));
      await expect.poll(async () => Boolean(await read()), { timeout: 10_000 }).toBe(true);
      return (await read()).recording;
    };
    await expect.poll(async () => {
      try { return (await library()).available; }
      catch { return false; }
    }, { timeout: 10_000 }).toBe(true);
    await use({ home, album, nested, mp3, origin, library, review, ready, command });
  } catch (error) {
    throw new Error('Archive test failed. Server output:\n' + logs, { cause: error });
  } finally {
    if (server?.exitCode === null && server.pid) {
      const stopped = once(server, 'exit');
      server.kill();
      await stopped;
    }
    await rm(home, { recursive: true, force: true, maxRetries: 5 });
  }
}

const audioUrl = (instance, recording) => instance.origin + '/api/audio/' + recording.id + '/' + recording.version;
const downloadUrl = (instance, recording) => audioUrl(instance, recording).replace('/api/audio/', '/api/download/');

test('exports approved MP3s for a GitHub Pages project site', async ({ page }, info) => {
  test.skip(info.project.name !== 'desktop', 'The export and static site are shared.');
  await setup(async ({ home, album, ready, command }) => {
    await copyFile(fixture, join(album, 'Private.mp3'));
    await copyFile(aac, join(album, 'Approved AAC.aac'));
    const approved = await ready(greek);
    await ready('Private.mp3');
    const approvedAac = await ready('Approved AAC.aac');
    await command('approve', approved.version);
    await command('approve', approvedAac.version);
    const snapshot = join(home, 'pages-1.zip');
    const site = join(home, 'site');
    await command('export', snapshot);
    await mkdir(site);
    await exec('tar.exe', ['-xf', snapshot, '-C', site]);

    const catalog = JSON.parse(await readFile(join(site, 'catalog.json'), 'utf8'));
    expect(catalog).toEqual({ version: 1, items: [approved] });
    const media = 'audio/' + approved.version + '.mp3';
    expect((await readFile(join(site, media))).equals(await readFile(fixture))).toBe(true);

    const origin = 'https://radio.example/radio-archive/';
    await page.route(origin + '**', async route => {
      const name = route.request().url().slice(origin.length) || 'index.html';
      await route.fulfill({ path: join(site, name) });
    });
    await page.goto(origin);
    await page.getByRole('button', { name: 'Play Μεσάνυχτα' }).click();
    await expect(page.getByRole('heading', { name: 'Pending review' })).toBeHidden();
    await expect.poll(() => page.locator('audio').evaluate(audio => audio.currentTime)).toBeGreaterThan(0);
    await expect(page.getByRole('link', { name: 'Download Μεσάνυχτα' })).toHaveAttribute('href', './' + media);

    await command('revoke', approved.version);
    const revoked = join(home, 'pages-2.zip');
    await command('export', revoked);
    const { stdout } = await exec('tar.exe', ['-xOf', revoked, 'catalog.json']);
    expect(JSON.parse(stdout).items).toEqual([]);
  });
});

test('discovers and safely serves only approved recording versions', async ({}, info) => {
  test.skip(info.project.name !== 'desktop', 'The HTTP and filesystem behavior is shared.');
  await setup(async instance => {
    const { home, album, nested, mp3, origin, library, review, ready, command } = instance;
    const lockedName = 'Locked & unfinished.mp3';
    const locked = join(nested, lockedName);
    await copyFile(fixture, locked);
    const writer = await open(locked, 'r+');
    const sidecar = join(nested, lockedName + '.icy');
    await writeFile(sidecar, 'Started recording');
    const outside = join(home, 'private');
    await mkdir(outside);
    const secret = join(outside, 'secret.mp3');
    await copyFile(fixture, secret);
    await symlink(outside, join(album, 'linked'), 'junction');
    await link(secret, join(album, 'alias.mp3'));
    await copyFile(aac, join(album, 'AAC sample.aac'));
    let first;
    try {
      first = await ready(greek);
      const entries = await review();
      expect(entries.some(item => item.relative.includes('Locked') || item.relative.includes('linked') ||
        item.relative.includes('alias'))).toBe(false);
      expect((await library()).total).toBe(0);
      expect((await fetch(audioUrl(instance, first))).status).toBe(404);
      await appendFile(locked, Buffer.alloc(32));
      expect((await review()).some(item => item.relative.endsWith(lockedName))).toBe(false);
    } finally {
      await writer.close();
    }
    expect(first).toMatchObject({ title: 'Μεσάνυχτα', station, show: 'Μεσάνυχτα', date: '2026-12-01', format: 'mp3' });
    expect(first.seconds).toBeGreaterThan(65);
    const secondary = await ready(lockedName);
    const adts = await ready('AAC sample.aac');
    await command('approve', first.version);
    await command('approve', adts.version);
    await expect.poll(async () => (await library()).total).toBe(2);
    expect((await library('?q=' + encodeURIComponent('ραδιο'))).items.map(item => item.id)).toEqual([first.id]);
    expect((await library('?from=2026-12-01&to=2026-12-01')).total).toBe(1);
    expect((await fetch(audioUrl(instance, secondary))).status).toBe(404);
    expect((await fetch(audioUrl(instance, adts), { method: 'HEAD' })).headers.get('content-type')).toBe('audio/aac');
    const source = await readFile(mp3);
    const url = audioUrl(instance, first);
    const head = await fetch(url, { method: 'HEAD' });
    expect(head.headers.get('accept-ranges')).toBe('bytes');
    expect(head.headers.get('content-length')).toBe(String(source.length));
    const range = await fetch(url, { headers: { Range: 'bytes=100000-100199', 'If-Range': head.headers.get('etag') } });
    expect(range.status).toBe(206);
    expect(range.headers.get('content-range')).toBe('bytes 100000-100199/' + source.length);
    expect(range.headers.get('content-type')).toBe('audio/mpeg');
    expect(Buffer.from(await range.arrayBuffer())).toEqual(source.subarray(100000, 100200));
    const suffix = await fetch(url, { headers: { Range: 'bytes=-20' } });
    expect(Buffer.from(await suffix.arrayBuffer())).toEqual(source.subarray(-20));
    const unsatisfiable = await fetch(url, { headers: { Range: 'bytes=99999999-' } });
    expect(unsatisfiable.status).toBe(416);
    const changed = await fetch(url, { headers: { Range: 'bytes=1-2', 'If-Range': '"changed"' } });
    expect(changed.status).toBe(200);
    await changed.body.cancel();
    const attachment = await fetch(downloadUrl(instance, first), { method: 'HEAD' });
    expect(attachment.headers.get('content-disposition')).toContain(encodeURIComponent('Ράδιο'));
    expect((await fetch(origin + '/api/audio/%2e%2e%2fprivate%2fsecret.mp3/fake')).status).toBe(404);
    expect((await fetch(origin + '/state/review.json')).status).toBe(404);
    expect(JSON.stringify(await library())).not.toContain(album);

    await appendFile(mp3, Buffer.alloc(64));
    expect((await fetch(url)).status).toBe(404);
    await expect.poll(async () => (await library()).total).toBe(1);
    await expect.poll(async () => (await review()).find(item => item.recording.id === first.id)?.recording.version)
      .not.toBe(first.version);
    const updated = await ready(greek);
    expect(updated.version).not.toBe(first.version);
    expect(updated.id).toBe(first.id);
    await expect(command('approve', first.version)).rejects.toThrow();
    await command('approve', updated.version);
    await expect.poll(async () => (await library()).total).toBe(2);
    const renamed = join(dirname(mp3), 'Renamed radio.mp3');
    await rename(mp3, renamed);
    const moved = await ready('Renamed radio.mp3');
    expect(moved.id).toBe(first.id);
    expect((await review()).filter(item => item.recording.id === first.id)).toHaveLength(1);
    await command('approve', moved.version);
    await expect.poll(async () => (await library()).total).toBe(2);
    await rm(renamed);
    expect((await fetch(audioUrl(instance, moved))).status).toBe(404);
    await expect.poll(async () => (await library()).total).toBe(1);
    await command('revoke', adts.version);
    expect((await fetch(audioUrl(instance, adts))).status).toBe(404);
    await command('approve', adts.version);
    await rename(album, album + '-offline');
    await expect.poll(async () => (await library()).available).toBe(false);
    expect((await library()).total).toBe(0);
    await rename(album + '-offline', album);
    await expect.poll(async () => (await library()).available).toBe(true);
  });
});

test('plays, seeks, resumes and refreshes the library', async ({ page }) => {
  await setup(async instance => {
    const first = await instance.ready(greek);
    await page.goto(instance.origin);
    const pending = page.getByRole('region', { name: 'Pending review' });
    await expect(pending.getByText('Μεσάνυχτα', { exact: true })).toBeVisible({ timeout: 1_500 });
    await expect(pending.getByRole('button')).toHaveCount(0);
    await instance.command('approve', first.version);
    await expect.poll(async () => (await instance.library()).total).toBe(1);
    await page.clock.install();
    await page.goto(instance.origin);
    await expect(pending).toBeHidden();
    const row = page.getByRole('listitem').filter({ hasText: 'Μεσάνυχτα' });
    await row.getByRole('button', { name: 'Play Μεσάνυχτα' }).click();
    const media = page.locator('audio');
    await expect.poll(() => media.evaluate(audio => !audio.paused && audio.currentTime > 0)).toBe(true);
    await page.getByRole('button', { name: 'Forward 30 seconds' }).click();
    await expect.poll(() => media.evaluate(audio => audio.currentTime)).toBeGreaterThan(25);
    await page.getByRole('button', { name: 'Back 15 seconds' }).click();
    await expect.poll(() => media.evaluate(audio => audio.currentTime)).toBeLessThan(25);
    await page.getByRole('slider', { name: 'Playback position' }).fill('36');
    await expect.poll(() => media.evaluate(audio => audio.currentTime)).toBeGreaterThan(35);
    await page.getByRole('combobox', { name: 'Playback speed' }).selectOption('1.5');
    expect(await media.evaluate(audio => audio.playbackRate)).toBe(1.5);
    const volume = page.getByRole('slider', { name: 'Volume' });
    if (await volume.isVisible()) {
      await volume.fill('0.4');
      expect(await media.evaluate(audio => audio.volume)).toBe(0.4);
    }
    await page.getByRole('searchbox').fill('does not match');
    await expect(page.getByText('No recordings match these filters.')).toBeVisible();
    expect(await media.evaluate(audio => audio.paused)).toBe(false);
    await page.getByRole('searchbox').fill('');
    await expect(row).toBeVisible();
    await page.getByRole('button', { name: 'Pause', exact: true }).click();
    const pausedAt = await media.evaluate(audio => audio.currentTime);
    await page.reload();
    await row.getByRole('button', { name: 'Play Μεσάνυχτα' }).click();
    await expect.poll(() => media.evaluate(audio => audio.currentTime)).toBeGreaterThan(pausedAt - 2);

    // Advance the scheduled refresh without waiting 30 wall-clock seconds.
    await copyFile(fixture, join(instance.album, 'Second broadcast.mp3'));
    const newest = await instance.ready('Second broadcast.mp3');
    await instance.command('approve', newest.version);
    await expect.poll(async () => (await instance.library()).total).toBe(2);
    await page.clock.fastForward(30_000);
    await expect(page.getByText('Second broadcast', { exact: true })).toBeVisible();
    expect(await media.evaluate(audio => audio.paused)).toBe(false);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  });
});
