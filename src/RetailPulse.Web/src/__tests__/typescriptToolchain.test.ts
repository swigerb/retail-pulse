import { execFileSync } from 'node:child_process';
import { lstatSync, readFileSync, readlinkSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, it, expect } from 'vitest';

/**
 * Pins the deliberate side-by-side TypeScript layout declared in package.json:
 *
 *   "typescript": "npm:@typescript/typescript6@..."  the TypeScript 6 JavaScript API, which
 *                                                    typescript-eslint still requires
 *   "@tsc/native": "npm:typescript@^7..."            the native TypeScript 7 compiler behind `tsc`
 *
 * npm hands a `.bin` name to the first package that claims it (node-path order), so renaming the
 * alias or changing the layout could silently give `tsc` back to TypeScript 6 while every build still
 * passes. These checks make that regression loud.
 *
 * Delete this file (and its tsconfig entries) together with the alias once typescript-eslint supports
 * TypeScript 7 and `typescript` can be a plain `^7` dependency.
 */

const webRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const nodeModules = join(webRoot, 'node_modules');

describe('TypeScript toolchain layout', () => {
  it('links node_modules/.bin/tsc to the native TypeScript 7 package', () => {
    const bin = join(nodeModules, '.bin', 'tsc');
    // POSIX: a symlink to the owning package. Windows: a cmd-shim script that names the owning package.
    const target = lstatSync(bin).isSymbolicLink() ? readlinkSync(bin) : readFileSync(bin, 'utf8');
    expect(target).toMatch(/@tsc[\\/]native[\\/]bin[\\/]tsc/);
  });

  it('runs the native TypeScript 7 compiler', { timeout: 30_000 }, () => {
    const launcher = join(nodeModules, '@tsc', 'native', 'bin', 'tsc');
    const output = execFileSync(process.execPath, [launcher, '--version'], { encoding: 'utf8' });
    expect(output.trim()).toMatch(/^Version 7\./);
  });

  it('keeps the TypeScript 6 JavaScript API available to typescript-eslint', () => {
    const typescript = createRequire(import.meta.url)('typescript') as { version: string };
    expect(typescript.version).toMatch(/^6\./);
  });
});
