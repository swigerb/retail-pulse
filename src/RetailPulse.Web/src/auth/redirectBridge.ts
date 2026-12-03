import { broadcastResponseToMainFrame } from '@azure/msal-browser/redirect-bridge';

/**
 * Entry module of `redirect.html`, the MSAL 5 redirect bridge (`redirectUri`). It only hands the raw
 * authentication response back to the main window (popup / silent iframe) or navigates a redirect
 * sign-in back to the page that started it. Keep it free of app code, `MsalProvider` and auth gates:
 * anything that touches MSAL here would race the bridge for the response.
 */
broadcastResponseToMainFrame().catch((error: unknown) => {
  console.error('MSAL redirect bridge could not process the authentication response.', error);
});
