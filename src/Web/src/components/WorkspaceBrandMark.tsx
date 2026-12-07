import { useEffect, useState } from 'react';
import { useAuth } from '../auth/AuthContext';
import { GeekLogo } from './GeekLogo';

export function workspaceLogoUrl(hasLogo?: boolean, revision?: number): string | undefined {
  if (!hasLogo) return undefined;
  return `/api/organizations/current/branding/logo/image?r=${revision ?? 0}`;
}

export function WorkspaceBrandMark({
  logoUrl,
  brandName,
  className,
}: {
  logoUrl?: string;
  brandName?: string;
  className?: string;
}) {
  const { authFetch } = useAuth();
  // null: no workspace logo (or it failed to load), so the Geek @ Your Spot logo is shown.
  const [src, setSrc] = useState<string | null>(logoUrl && !logoUrl.startsWith('/api/') ? logoUrl : null);

  useEffect(() => {
    let cancelled = false;
    let objectUrl: string | null = null;

    if (!logoUrl || !logoUrl.startsWith('/api/')) {
      setSrc(logoUrl || null);
      return;
    }

    void (async () => {
      try {
        const res = await authFetch(logoUrl);
        if (!res.ok || cancelled) return;
        const blob = await res.blob();
        if (cancelled) return;
        objectUrl = URL.createObjectURL(blob);
        setSrc(objectUrl);
      } catch {
        if (!cancelled) setSrc(null);
      }
    })();

    return () => {
      cancelled = true;
      if (objectUrl) URL.revokeObjectURL(objectUrl);
    };
  }, [logoUrl, authFetch]);

  if (!src) return <GeekLogo className={className} />;
  return <img src={src} alt={brandName || 'Workspace'} className={className} />;
}
