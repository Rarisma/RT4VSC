// Shared by the webviews' HTML shells.
import { randomBytes } from 'crypto';

/** A fresh nonce for one page load's Content-Security-Policy. */
export const cspNonce = (): string => randomBytes(24).toString('base64url');

/** Directives `default-src 'none'` doesn't cover: no form posts and no <base> from raw HTML in a note. */
export const CSP_LOCKDOWN = ["base-uri 'none'", "form-action 'none'"];
