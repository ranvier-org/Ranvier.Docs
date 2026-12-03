import assert from 'node:assert/strict';
import { test } from 'node:test';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { readFile, mkdtemp, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';

const exec = promisify(execFile);
const workspace = new URL('../..', import.meta.url);
const root = await import('node:url').then(({ fileURLToPath }) => fileURLToPath(workspace));
const python = process.platform === 'win32' ? 'py' : 'python3';
const bootstrap = [...(process.platform === 'win32' ? ['-3'] : []), path.join(root, 'Build/bootstrap.py')];
const explain = async args => {
  const { stdout } = await exec(python, [...bootstrap, ...args, '--explain', '--json'], {
    cwd: root, windowsHide: true, maxBuffer: 2 * 1024 * 1024, env: { ...process.env, CI: 'true' }
  });
  return JSON.parse(stdout.trim());
};

function stages(tree) {
  return tree.stages.flatMap(function visit(stage) {
    return [stage, ...stage.nested.flatMap(visit)];
  });
}

test('the compiled command accepts repeated source paths and previews without test stages', async () => {
  const tree = await explain(['docs', '--watch', '--source', 'view=C:/A Checkout/View', '--source', 'css=C:/Another Checkout/Css']);
  const resolved = stages(tree);
  assert.equal(resolved.find(stage => stage.name === 'preview').skippedReason, undefined);
  assert.ok(!resolved.some(stage => stage.name.startsWith('test ')));
  const preparation = resolved.find(stage => stage.name === 'prepare source content and runnable assets');
  assert.ok(preparation.commands[0].includes('"view=C:/A Checkout/View"'));
  assert.ok(preparation.commands[0].includes('"css=C:/Another Checkout/Css"'));
});

test('full verification and focused tests share the stage tree used by CI', async () => {
  const full = stages(await explain(['verify']));
  for (const suite of ['node', 'examples', 'theme', 'metadata', 'browser']) assert.ok(full.some(stage => stage.name === `test ${suite}`));
  const focused = stages(await explain(['test', '--suite', 'theme']));
  assert.deepEqual(focused.filter(stage => stage.name.startsWith('test ')).map(stage => stage.name), ['test theme']);
  const workflow = await readFile(new URL('.github/workflows/docs.yml', workspace), 'utf8');
  assert.ok(workflow.includes('./build.sh verify'));
  assert.ok(!/run: (?:npm|npx)/.test(workflow));
});

test('repository commands inherit the coordinated source environment outside the workspace', async () => {
  const scratch = await mkdtemp(path.join(tmpdir(), 'ranvier-docs-env-'));
  try {
    const probe = path.join(scratch, 'probe.cjs');
    await writeFile(probe, [
      "const assert = require('node:assert/strict');",
      "const path = require('node:path');",
      "if (path.basename(process.argv[1] || '') === 'check-output.mjs') {",
      "assert.equal(process.cwd(), process.env.RANVIER_DOCS_ROOT);",
      "assert.equal(process.env.RanvierTrace, 'true');",
      "assert.equal(path.normalize(process.env.CustomBeforeMicrosoftCommonTargets), path.join(process.cwd(), 'src/SourceDependencies.targets'));",
      "console.log('Coordinated compilation environment verified.');",
      "process.exit(0); }"
    ].join('\n'));
    const { stdout } = await exec(python, [...bootstrap, 'check'], {
      cwd: scratch, windowsHide: true,
      env: { ...process.env, NODE_OPTIONS: '--require ' + JSON.stringify(probe), CI: 'true' }
    });
    assert.match(stdout, /Coordinated compilation environment verified/);
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
});
