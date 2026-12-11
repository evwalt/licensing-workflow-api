import { spawn, spawnSync } from 'node:child_process';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir, platform, arch, release } from 'node:os';
import { join, resolve } from 'node:path';
import { setTimeout as pause } from 'node:timers/promises';
import { DatabaseSync } from 'node:sqlite';

const dotnet = process.env.DOTNET ?? 'dotnet';
const app = resolve(process.argv[2] ??
    'src/LicensingWorkflow.Api/bin/Release/net10.0/LicensingWorkflow.Api.dll');
const directory = await mkdtemp(join(tmpdir(), 'licensing-availability-'));
const database = join(directory, 'shared.db');
const env = {
    ...process.env,
    ASPNETCORE_ENVIRONMENT: 'Production',
    DOTNET_ENVIRONMENT: 'Production',
    ASPNETCORE_URLS: 'http://127.0.0.1:0',
    Database__Provider: 'Sqlite',
    Database__InitializeOnStartup: 'false',
    ConnectionStrings__Default: `Data Source=${database}`,
    Import__InboxPath: '',
    Logging__LogLevel__Default: 'Warning',
    'Logging__LogLevel__Microsoft.Hosting.Lifetime': 'Information',
    'Logging__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics': 'Information',
};
const children = new Map();
const controller = new AbortController();
process.once('SIGINT', () => controller.abort());
process.once('SIGTERM', () => controller.abort());
const wait = ms => pause(ms, undefined, { signal: controller.signal });

function launch() {
    const child = spawn(dotnet, [app], { cwd: directory, env, stdio: ['ignore', 'pipe', 'pipe'] });
    const state = { child, output: '', stopped: false };
    for (const stream of [child.stdout, child.stderr]) {
        stream.setEncoding('utf8');
        stream.on('data', data => { state.output = (state.output + data).slice(-16000); });
    }
    state.exit = new Promise(resolve => {
        const finish = (code, signal) => {
            state.stopped = true;
            children.delete(child.pid);
            resolve({ code, signal });
        };
        child.once('error', error => {
            state.output += error.message;
            finish(1, null);
        });
        child.once('close', finish);
    });
    children.set(child.pid, state);
    return state;
}

async function stop(state) {
    if (!state.stopped) {
        state.child.kill('SIGTERM');
        const timer = setTimeout(() => state.child.kill('SIGKILL'), 32000);
        try {
            return await state.exit;
        } finally {
            clearTimeout(timer);
        }
    }
    return state.exit;
}

async function start(name) {
    const state = launch();
    const deadline = performance.now() + 15000;
    while (performance.now() < deadline && !state.stopped) {
        const url = state.output.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/)?.[1];
        if (url && await request(url)) {
            console.log(`${name} ready (pid ${state.child.pid})`);
            state.url = url;
            return state;
        }
        await wait(50);
    }
    throw new Error(`${name} failed readiness\n${state.output}`);
}

async function request(url, query = '') {
    try {
        const response = await fetch(`${url}/health/ready${query}`, { signal: AbortSignal.timeout(2000) });
        return await response.text() === 'Healthy' && response.status === 200;
    } catch {
        return false;
    }
}

try {
    const system = platform() === 'darwin'
        ? `macOS ${spawnSync('sw_vers', ['-productVersion'], { encoding: 'utf8' }).stdout.trim()}`
        : `${platform()} ${release()}`;
    console.log(`${system} ${arch()}; Node ${process.version}; .NET SDK ${spawnSync(dotnet, ['--version'], { encoding: 'utf8' }).stdout.trim()}`);
    const init = spawnSync(dotnet, [app, '--initialize-database'], { cwd: directory, env, encoding: 'utf8', timeout: 15000 });
    if (init.status !== 0) throw new Error(init.error?.message ?? init.stderr);
    // Rollback-journal mode lets the separate drain check hold an exclusive lock against a read.
    const setup = new DatabaseSync(database);
    setup.exec('PRAGMA journal_mode = DELETE');
    setup.close();
    const backends = [await start('A'), await start('B')];
    const latency = [];
    const routed = [0, 0];
    let failures = 0;
    let duringRestart = 0;
    let restartFailures = 0;
    let draining = false;
    let restarted = false;
    let trafficAfterRestart = 0;
    const outstanding = [new Set(), new Set()];

    // Start requests at 20 per second. Each request gets one attempt on an admitted backend.
    const traffic = (async () => {
        const pending = [];
        const began = performance.now();
        for (let i = 0; i < 160; i++) {
            await wait(Math.max(0, began + i * 50 - performance.now()));
            const index = draining ? 1 : i % backends.length;
            const inRestart = draining;
            const sent = performance.now();
            routed[index]++;
            if (inRestart) duringRestart++;
            if (restarted) trafficAfterRestart++;
            const task = request(backends[index].url).then(ok => {
                latency.push(performance.now() - sent);
                if (!ok) {
                    failures++;
                    if (inRestart) restartFailures++;
                    console.error(`Request ${i + 1} failed on ${index === 0 ? 'A' : 'B'}`);
                }
            }).finally(() => outstanding[index].delete(task));
            outstanding[index].add(task);
            pending.push(task);
        }
        await Promise.all(pending);
    })();

    const restart = (async () => {
        await wait(2000);
        draining = true;
        const began = performance.now();
        console.log('A removed from rotation; waiting for dispatched requests');
        await Promise.all(outstanding[0]);
        console.log('Sending SIGTERM to A');
        const result = await stop(backends[0]);
        if (result.code !== 0) throw new Error(`A shutdown failed: ${JSON.stringify(result)}`);
        await wait(1000);
        backends[0] = await start('A replacement');
        draining = false;
        restarted = true;
        console.log(`A readmitted after ${Math.round(performance.now() - began)} ms`);
    })();

    await Promise.all([traffic, restart]);
    latency.sort((a, b) => a - b);
    const percentile = p => latency[Math.ceil(latency.length * p) - 1].toFixed(2);
    console.log(`Requests: ${latency.length}; failed: ${failures}; routed A/B: ${routed.join('/')}`);
    console.log(`During restart: ${duringRestart}; failed: ${restartFailures}`);
    console.log(`Latency (ms): p50 ${percentile(0.50)}, p95 ${percentile(0.95)}, p99 ${percentile(0.99)}, max ${percentile(1)}`);
    if (failures || duringRestart === 0 || trafficAfterRestart === 0 || routed.includes(0)) process.exitCode = 1;

    // Keep a real database-backed request in flight while the second worker shuts down.
    const lock = new DatabaseSync(database);
    const worker = backends[1];
    try {
        lock.exec('BEGIN EXCLUSIVE');
        const inflight = request(worker.url, '?drain=1');
        const deadline = performance.now() + 1000;
        while (!worker.output.includes('/health/ready?drain=1') && performance.now() < deadline)
            await wait(10);
        if (!worker.output.includes('/health/ready?drain=1'))
            throw new Error('Drain check request did not reach the server');
        await wait(50);
        const shutdown = stop(worker);
        while (!worker.output.includes('Application is shutting down') && performance.now() < deadline)
            await wait(10);
        if (!worker.output.includes('Application is shutting down'))
            throw new Error('Drain check did not observe shutdown');
        lock.exec('COMMIT');
        if (!await inflight || (await shutdown).code !== 0)
            throw new Error('In-flight request did not complete during shutdown');
        console.log('Drain check: in-flight readiness request completed with HTTP 200 after SIGTERM');
    } finally {
        lock.close();
    }
} catch (error) {
    controller.abort();
    console.error(error.message);
    process.exitCode = 1;
} finally {
    await Promise.all([...children.values()].map(stop));
    await rm(directory, { recursive: true, force: true });
}
