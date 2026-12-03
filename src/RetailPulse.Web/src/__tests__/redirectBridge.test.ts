import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const broadcastResponseToMainFrame = vi.hoisted(() => vi.fn());

vi.mock('@azure/msal-browser/redirect-bridge', () => ({ broadcastResponseToMainFrame }));

beforeEach(() => {
  vi.resetModules();
});

afterEach(() => {
  vi.restoreAllMocks();
});

describe('MSAL redirect bridge entry module', () => {
  it('hands the authentication response to the main frame as soon as it loads', async () => {
    broadcastResponseToMainFrame.mockResolvedValue(undefined);

    await import('../auth/redirectBridge');

    expect(broadcastResponseToMainFrame).toHaveBeenCalledTimes(1);
  });

  it('logs a failed hand-off instead of leaving an unhandled rejection', async () => {
    const failure = new Error('response could not be parsed');
    broadcastResponseToMainFrame.mockRejectedValue(failure);
    const consoleError = vi.spyOn(console, 'error').mockImplementation(() => {});

    await import('../auth/redirectBridge');

    await vi.waitFor(() => {
      expect(consoleError).toHaveBeenCalledWith(expect.stringContaining('redirect bridge'), failure);
    });
  });
});
