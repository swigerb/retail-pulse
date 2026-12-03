import { describe, it, expect, vi, beforeEach } from 'vitest';
import { EventType, type AccountInfo, type EventMessage } from '@azure/msal-browser';

const msal = vi.hoisted(() => ({
  addEventCallback: vi.fn(),
  getActiveAccount: vi.fn(),
  getAllAccounts: vi.fn(),
  handleRedirectPromise: vi.fn(),
  setActiveAccount: vi.fn(),
}));

vi.mock('@azure/msal-browser', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@azure/msal-browser')>()),
  PublicClientApplication: class {
    initialize = vi.fn(async () => {});
    addEventCallback = msal.addEventCallback;
    getActiveAccount = msal.getActiveAccount;
    getAllAccounts = msal.getAllAccounts;
    handleRedirectPromise = msal.handleRedirectPromise;
    setActiveAccount = msal.setActiveAccount;
  },
}));

vi.mock('../auth/authConfig', () => ({
  authConfig: { isConfigured: true, msalConfig: { auth: { clientId: 'client' } } },
}));

const account = { homeAccountId: 'home', username: 'user@example.com' } as AccountInfo;

function event(eventType: EventMessage['eventType'], payload: EventMessage['payload']): EventMessage {
  return { eventType, interactionType: null, payload, error: null, correlationId: 'correlation', timestamp: 0 };
}

/** Boots a fresh msalInstance module and returns the callback it registered for MSAL events. */
async function bootAndGetEventCallback(): Promise<(message: EventMessage) => void> {
  const { initializeMsal } = await import('../auth/msalInstance');
  await initializeMsal();
  expect(msal.addEventCallback).toHaveBeenCalledTimes(1);
  return msal.addEventCallback.mock.calls[0][0] as (message: EventMessage) => void;
}

beforeEach(() => {
  vi.resetModules();
  msal.handleRedirectPromise.mockResolvedValue(null);
  msal.getActiveAccount.mockReturnValue(null);
  msal.getAllAccounts.mockReturnValue([]);
});

describe('initializeMsal — MSAL 5 event payloads', () => {
  it('adopts the AccountInfo that LOGIN_SUCCESS carries as the active account', async () => {
    const onEvent = await bootAndGetEventCallback();

    onEvent(event(EventType.LOGIN_SUCCESS, account));

    expect(msal.setActiveAccount).toHaveBeenCalledExactlyOnceWith(account);
  });

  it('adopts the account of the AuthenticationResult that ACQUIRE_TOKEN_SUCCESS carries', async () => {
    const onEvent = await bootAndGetEventCallback();

    onEvent(event(EventType.ACQUIRE_TOKEN_SUCCESS, { account, accessToken: 'token' } as EventMessage['payload']));

    expect(msal.setActiveAccount).toHaveBeenCalledExactlyOnceWith(account);
  });

  it('leaves the active account alone when an event has no usable account', async () => {
    const onEvent = await bootAndGetEventCallback();

    onEvent(event(EventType.LOGIN_SUCCESS, null));
    onEvent(event(EventType.ACQUIRE_TOKEN_SUCCESS, null));
    onEvent(event(EventType.ACQUIRE_TOKEN_SUCCESS, { account: null } as EventMessage['payload']));
    onEvent(event(EventType.LOGOUT_SUCCESS, account));

    expect(msal.setActiveAccount).not.toHaveBeenCalled();
  });
});
