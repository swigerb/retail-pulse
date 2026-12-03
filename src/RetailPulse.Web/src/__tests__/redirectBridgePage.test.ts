import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, it, expect } from 'vitest';

/**
 * Source-level contract for the hosting side of the MSAL 5 redirect bridge. MSAL requires the bridge
 * page to be a same-origin, bundled page with a static title, served without a Cross-Origin-Opener-Policy
 * and without caching, and never behind a rewrite, redirect or role rule. The emitted-output half of this
 * contract is asserted per auth mode by scripts/provider-build-matrix.mjs (`npm run test:provider-matrix`).
 */

const webRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');

interface SwaRoute {
  route: string;
  headers?: Record<string, string>;
  rewrite?: string;
  redirect?: string;
  allowedRoles?: string[];
}

interface SwaConfig {
  globalHeaders?: Record<string, string>;
  routes?: SwaRoute[];
}

const redirectHtml = readFileSync(join(webRoot, 'redirect.html'), 'utf8');
const swaConfig = JSON.parse(
  readFileSync(join(webRoot, 'public', 'staticwebapp.config.json'), 'utf8'),
) as SwaConfig;
const bridgeRoute = swaConfig.routes?.find((route) => route.route === '/redirect.html');

describe('redirect.html (MSAL redirect bridge page)', () => {
  it('has a static, generic title so the raw response URL is never shown as the tab title', () => {
    expect(redirectHtml).toMatch(/<title>Signing in<\/title>/);
  });

  it('runs exactly one bundled same-origin module and no inline script', () => {
    const scripts = [...redirectHtml.matchAll(/<script\b([^>]*)>([\s\S]*?)<\/script>/gi)];

    expect(scripts).toHaveLength(1);
    const [, attributes, inlineBody] = scripts[0];
    expect(inlineBody.trim()).toBe('');
    expect(attributes).toMatch(/\btype="module"/);
    expect(attributes).toMatch(/\bsrc="\/src\/auth\/redirectBridge\.ts"/);
  });

  it('restricts scripts to the same origin and references no external URL', () => {
    expect(redirectHtml).toMatch(/http-equiv="Content-Security-Policy"[^>]*script-src 'self'/);
    expect(redirectHtml).not.toMatch(/https?:\/\//i);
  });
});

describe('public/staticwebapp.config.json (Azure Static Web Apps)', () => {
  it('declares a route for the bridge page that serves it as-is', () => {
    expect(bridgeRoute).toBeDefined();
    expect(bridgeRoute).not.toHaveProperty('rewrite');
    expect(bridgeRoute).not.toHaveProperty('redirect');
    expect(bridgeRoute).not.toHaveProperty('allowedRoles');
  });

  it('serves the bridge page uncached and without a Cross-Origin-Opener-Policy', () => {
    const effective = Object.fromEntries(
      Object.entries({ ...swaConfig.globalHeaders, ...bridgeRoute?.headers })
        .filter(([, value]) => value !== '')
        .map(([name, value]) => [name.toLowerCase(), value]),
    );

    expect(effective['cache-control']).toBe('no-store');
    expect(effective).not.toHaveProperty('cross-origin-opener-policy');
  });
});
