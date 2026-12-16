// SPDX-License-Identifier: AGPL-3.0-only
import React, { useCallback, useEffect, useState } from 'react';
import { Link, Navigate, useSearchParams } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext';
import { Link2, Loader2, ShieldAlert } from 'lucide-react';

interface ReviewWorkspace {
  companyId: string;
  slug: string;
  name: string;
  role: string;
}

interface ConnectReview {
  /** The app asking: Geek-Cater (a catering business) or Geek-POS (a merchant in the payments service). */
  appName?: string;
  app?: 'geek-cater' | 'geek-pos';
  businessName: string;
  expiresAt: string;
  status: 'pending' | 'approved' | 'denied' | 'expired';
  signedInWithGeekOAuthAs: string | null;
  subMatches: boolean;
  workspaces: ReviewWorkspace[];
}

const PATH = '/integrations/geek-cater/connect';

/**
 * A Geek-Cater business asks to be connected to a workspace. The person who started it in Geek-Cater approves it here,
 * signed in through GeekOAuth as the same person, and picks a workspace they own or administer.
 */
export const GeekCaterConnect: React.FC = () => {
  const { isAuthenticated, isLoading, authFetch, user } = useAuth();
  const [params] = useSearchParams();
  const requestId = params.get('request_id')?.trim() ?? '';
  const returnPath = `${PATH}?request_id=${encodeURIComponent(requestId)}`;

  const [review, setReview] = useState<ConnectReview | null>(null);
  const [companyId, setCompanyId] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback(async () => {
    if (!requestId) {
      setError('This link is missing its connection request.');
      return;
    }
    setError(null);
    const res = await authFetch(`/api/integrations/geek-cater/connect-requests/${encodeURIComponent(requestId)}/review`);
    const body = await res.json().catch(() => null);
    if (!res.ok) {
      setReview(null);
      setError(res.status === 404 ? 'This connection request does not exist.' : body?.detail || 'This connection request could not be loaded.');
      return;
    }
    const data = body as ConnectReview;
    setReview(data);
    if (data.workspaces.length === 1) setCompanyId(data.workspaces[0].companyId);
  }, [authFetch, requestId]);

  useEffect(() => {
    if (!isLoading && isAuthenticated && requestId) void load();
  }, [isAuthenticated, isLoading, load, requestId]);

  const decide = async (decision: 'approve' | 'deny') => {
    if (!requestId || busy) return;
    if (decision === 'approve' && !companyId) {
      setError('Choose a workspace.');
      return;
    }
    setBusy(true);
    setError(null);
    try {
      const res = await authFetch(
        `/api/integrations/geek-cater/connect-requests/${encodeURIComponent(requestId)}/${decision}`,
        {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: decision === 'approve' ? JSON.stringify({ companyId }) : '{}',
        },
      );
      const body = await res.json().catch(() => null);
      if (!res.ok || !body?.redirectTo) {
        setError(body?.detail || 'Could not complete this connection.');
        setBusy(false);
        if (res.status === 409 || res.status === 410) void load();
        return;
      }
      window.location.assign(body.redirectTo as string);
    } catch {
      setError('Could not complete this connection.');
      setBusy(false);
    }
  };

  if (isLoading) {
    return (
      <div className="flex min-h-screen items-center justify-center bg-[var(--bg-canvas)]">
        <Loader2 className="h-6 w-6 animate-spin text-[var(--brand-primary)]" />
      </div>
    );
  }

  if (!isAuthenticated) {
    return (
      <Navigate
        to="/login"
        replace
        state={{ from: { pathname: PATH, search: requestId ? `?request_id=${encodeURIComponent(requestId)}` : '' } }}
      />
    );
  }

  const appLabel = review?.appName ?? (review?.app === 'geek-pos' ? 'Geek-POS' : 'Geek-Cater');
  const closed = review && review.status !== 'pending';
  const closedMessage =
    review?.status === 'expired'
      ? `This connection request expired. Start again from ${appLabel}.`
      : review?.status === 'approved'
        ? 'This connection request was already approved.'
        : review?.status === 'denied'
          ? 'This connection request was already denied.'
          : null;

  return (
    <div className="min-h-screen bg-[var(--bg-canvas)] text-[var(--text-main)] flex items-center justify-center p-4">
      <div className="w-full max-w-md rounded-2xl border border-[var(--border-subtle)] bg-[var(--bg-surface)] p-6 shadow-sm">
        <div className="flex items-center gap-3 mb-4">
          <div className="h-10 w-10 rounded-xl bg-[var(--brand-primary)]/10 flex items-center justify-center">
            <Link2 className="h-5 w-5 text-[var(--brand-primary)]" />
          </div>
          <div>
            <h1 className="text-lg font-semibold">
              {review ? `Connect ${review.businessName} (${review.appName ?? 'Geek-Cater'}) to a Geek-Accounting workspace` : 'Connect an app'}
            </h1>
            <p className="text-sm text-[var(--text-muted)]">Signed in as {user?.email}</p>
          </div>
        </div>

        {error && (
          <div className="mb-4 flex gap-2 rounded-lg border border-amber-500/30 bg-amber-500/10 p-3 text-sm">
            <ShieldAlert className="h-4 w-4 shrink-0 mt-0.5" />
            <span>{error}</span>
          </div>
        )}

        {!review && !error && (
          <div className="flex justify-center py-8">
            <Loader2 className="h-5 w-5 animate-spin text-[var(--brand-primary)]" />
          </div>
        )}

        {review && closed && closedMessage && <p className="mb-4 text-sm">{closedMessage}</p>}

        {review && !closed && (
          <>
            {review.app === 'geek-pos' ? (
              <p className="mb-4 text-sm text-[var(--text-muted)]">
                Geek-POS will be able to read this workspace&apos;s clients, invoices and chart of accounts, make a clearing bank account
                for its payment provider, and post the payments it takes there: each payment as a receipt (applied to its invoice when
                there is one), the provider&apos;s fee, and refunds. It cannot change clients, invoices or anything else.
              </p>
            ) : (
              <p className="mb-4 text-sm text-[var(--text-muted)]">
                Geek-Cater will be able to see and change this workspace&apos;s clients and their contacts, draft, read, issue and
                void sales invoices for its bookings, create and post credit notes for them, and record payments. It cannot reach
                anything else. A business that connected before can approve again here to allow this.
              </p>
            )}

            {!review.subMatches && (
              <div className="mb-4 rounded-lg border border-amber-500/30 bg-amber-500/10 p-3 text-sm">
                <p className="mb-2">
                  {review.signedInWithGeekOAuthAs
                    ? 'You signed in with a different GeekOAuth account than the one that started this connection.'
                    : 'Sign in to Geek-Accounting with GeekOAuth as the person who started this connection.'}
                </p>
                <a
                  href={`/api/auth/geek/start?returnTo=${encodeURIComponent(returnPath)}`}
                  className="inline-block rounded-lg bg-[var(--brand-primary)] px-3 py-1.5 text-sm font-semibold text-white"
                >
                  Sign in with GeekOAuth
                </a>
              </div>
            )}

            {review.workspaces.length === 0 ? (
              <p className="mb-4 text-sm">
                You don&apos;t own or administer any workspace. Ask a workspace owner to approve this connection.
              </p>
            ) : (
              <fieldset className="mb-6 space-y-2" disabled={busy}>
                <legend className="mb-2 text-sm text-[var(--text-muted)]">Workspace</legend>
                {review.workspaces.map((workspace) => (
                  <label
                    key={workspace.companyId}
                    className="flex cursor-pointer items-center gap-3 rounded-lg border border-[var(--border-subtle)] px-3 py-2 text-sm"
                  >
                    <input
                      type="radio"
                      name="workspace"
                      value={workspace.companyId}
                      checked={companyId === workspace.companyId}
                      onChange={() => setCompanyId(workspace.companyId)}
                    />
                    <span className="flex-1 font-medium">{workspace.name}</span>
                    <span className="text-xs text-[var(--text-muted)]">{workspace.role}</span>
                  </label>
                ))}
              </fieldset>
            )}

            <div className="flex gap-3">
              <button
                type="button"
                disabled={busy || !review.subMatches || !companyId}
                onClick={() => void decide('approve')}
                className="flex-1 rounded-lg bg-[var(--brand-primary)] px-4 py-2.5 text-sm font-semibold text-white disabled:opacity-50"
              >
                {busy ? 'Working…' : 'Approve'}
              </button>
              <button
                type="button"
                disabled={busy}
                onClick={() => void decide('deny')}
                className="flex-1 rounded-lg border border-[var(--border-subtle)] px-4 py-2.5 text-sm font-semibold disabled:opacity-50"
              >
                Deny
              </button>
            </div>
          </>
        )}

        <p className="mt-6 text-center text-xs text-[var(--text-muted)]">
          <Link to="/select-org" className="text-[var(--brand-primary)]">Back to Geek-Accounting</Link>
        </p>
      </div>
    </div>
  );
};

export default GeekCaterConnect;
