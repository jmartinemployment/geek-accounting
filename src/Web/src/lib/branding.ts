/**
 * Centralized white-label brand configuration for the web app.
 *
 * Every user-facing brand string, legal URL, support address, and download
 * filename prefix resolves through this module so deployments can rebrand
 * via Vite environment variables (`VITE_BRAND_*`) without editing components.
 */

const env = import.meta.env as Record<string, string | undefined>;

function read(key: string, fallback: string): string {
  const value = env[key]?.trim();
  return value && value.length > 0 ? value : fallback;
}

export const BRAND = {
  /** Full display name shown in headers, emails, PDFs, and dialogs. */
  name: read('VITE_BRAND_NAME', 'Geek Accounting'),
  /** Short parent brand name shown in alt text and attribution. */
  orgName: read('VITE_BRAND_ORG_NAME', 'Geek @ Your Spot'),
  /** Lowercase slug prefix used for downloaded filenames (e.g. recovery codes). */
  filePrefix: read('VITE_BRAND_FILE_PREFIX', 'geek-accounting'),
  /** Public support email address shown on auth/error states. */
  supportEmail: read('VITE_BRAND_SUPPORT_EMAIL', 'support@geekatyourspot.com'),
  /** Legal links shown on sign-in, sign-up, and AI settings. */
  privacyPolicyUrl: read('VITE_BRAND_PRIVACY_URL', 'https://www.accountgo.dev/legal/privacy-policy/'),
  termsOfUseUrl: read('VITE_BRAND_TERMS_URL', 'https://www.accountgo.dev/legal/terms-of-use/'),
  aiDisclosureUrl: read('VITE_BRAND_AI_DISCLOSURE_URL', 'https://www.accountgo.dev/legal/ai-disclosure/'),
  /** Heading placed inside exported emergency recovery codes text files. */
  get recoveryCodesTitle(): string {
    return `${this.name.toUpperCase()} EMERGENCY RECOVERY CODES`;
  },
} as const;
