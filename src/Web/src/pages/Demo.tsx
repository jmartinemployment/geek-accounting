import React, { useEffect, useRef, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { Loader2 } from 'lucide-react';
import { useAuth } from '../auth/AuthContext';
import { readApiJson } from '../auth/readApiJson';
import { setPersistedOrgSlug } from '../lib/storage';
import './login-geek.css';

export const Demo: React.FC = () => {
  const navigate = useNavigate();
  const { completeSession } = useAuth();
  const started = useRef(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (started.current) return;
    started.current = true;

    void (async () => {
      try {
        const res = await fetch('/api/auth/demo', { method: 'POST', credentials: 'include' });
        const data = await readApiJson(res);
        if (!res.ok) {
          setError(data?.detail || data?.title || 'The live demo is unavailable right now.');
          return;
        }
        completeSession(data);
        const firstOrg = Array.isArray(data?.organizations) ? data.organizations[0] : null;
        if (firstOrg?.slug) {
          setPersistedOrgSlug(firstOrg.slug);
          navigate(`/org/${encodeURIComponent(firstOrg.slug)}/dashboard`, { replace: true });
        } else {
          navigate('/select-org', { replace: true });
        }
      } catch {
        setError('The live demo is unavailable right now.');
      }
    })();
  }, [completeSession, navigate]);

  return (
    <div className="ag-auth-page">
      <img src="/geek-logo-white.svg" alt="Geek @ Your Spot" className="ag-auth-logo" width={124} height={51} />
      <div className="ag-auth-card ag-auth-card-center" role="status" aria-live="polite" aria-busy={!error}>
        {error ? (
          <>
            <h1 className="ag-auth-title">Demo unavailable</h1>
            <p className="ag-auth-error" role="alert">{error}</p>
            <p className="ag-auth-footer">
              <a href="/login">Go to sign in</a>
            </p>
          </>
        ) : (
          <>
            <Loader2 aria-hidden="true" className="mx-auto mb-3 h-7 w-7 animate-spin" />
            <h1 className="ag-auth-title" style={{ fontSize: '1.25rem' }}>Opening live demo</h1>
            <p className="ag-auth-hint" style={{ marginBottom: 0 }}>
              Loading the read-only sample workspace…
            </p>
          </>
        )}
      </div>
    </div>
  );
};

export default Demo;
