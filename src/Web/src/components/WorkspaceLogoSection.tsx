import { useEffect, useRef, useState } from 'react';
import { AlertCircle, Image as ImageIcon, Trash2, Upload } from 'lucide-react';
import { useAuth } from '../auth/AuthContext';

export interface WorkspaceLogoMetadata {
  hasLogo: boolean;
  revision: number;
  contentType: string | null;
  byteCount: number | null;
  maxUploadBytes: number;
}

export function WorkspaceLogoSection({
  canManage,
  onLogoChange,
}: {
  canManage: boolean;
  onLogoChange?: (hasLogo: boolean, revision: number) => void;
}) {
  const { authFetch } = useAuth();
  const [logo, setLogo] = useState<WorkspaceLogoMetadata | null>(null);
  const [imageUrl, setImageUrl] = useState<string | null>(null);
  const [localFile, setLocalFile] = useState<File | null>(null);
  const [localPreviewUrl, setLocalPreviewUrl] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);
  const savedUrlRef = useRef<string | null>(null);
  const localUrlRef = useRef<string | null>(null);

  const setSavedImageUrl = (url: string | null) => {
    if (savedUrlRef.current && savedUrlRef.current !== url) URL.revokeObjectURL(savedUrlRef.current);
    savedUrlRef.current = url;
    setImageUrl(url);
  };

  const setLocalPreview = (url: string | null) => {
    if (localUrlRef.current && localUrlRef.current !== url) URL.revokeObjectURL(localUrlRef.current);
    localUrlRef.current = url;
    setLocalPreviewUrl(url);
  };

  const loadLogo = async (cancelledRef: { current: boolean }) => {
    try {
      const res = await authFetch('/api/organizations/current/branding/logo');
      if (!res.ok) {
        if (!cancelledRef.current) setLogo(null);
        return;
      }
      const data = (await res.json()) as WorkspaceLogoMetadata;
      if (cancelledRef.current) return;
      setLogo(data);

      if (data.hasLogo) {
        const imgRes = await authFetch(`/api/organizations/current/branding/logo/image?r=${data.revision}`);
        if (cancelledRef.current) return;
        if (imgRes.ok) {
          const blob = await imgRes.blob();
          if (cancelledRef.current) return;
          setSavedImageUrl(URL.createObjectURL(blob));
        } else {
          setSavedImageUrl(null);
        }
      } else {
        setSavedImageUrl(null);
      }
    } catch (err) {
      if (!cancelledRef.current) {
        setError(err instanceof Error ? err.message : 'Failed to load logo.');
      }
    }
  };

  useEffect(() => {
    const cancelledRef = { current: false };
    setSavedImageUrl(null);
    setLocalPreview(null);
    setLocalFile(null);
    if (fileInputRef.current) fileInputRef.current.value = '';
    setError(null);
    setNotice(null);
    void loadLogo(cancelledRef);
    return () => {
      cancelledRef.current = true;
      if (savedUrlRef.current) {
        URL.revokeObjectURL(savedUrlRef.current);
        savedUrlRef.current = null;
      }
      if (localUrlRef.current) {
        URL.revokeObjectURL(localUrlRef.current);
        localUrlRef.current = null;
      }
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [authFetch]);

  const handleFileChange = (e: React.ChangeEvent<HTMLInputElement>) => {
    setError(null);
    setNotice(null);
    const files = e.target.files;
    if (!files || files.length === 0) {
      setLocalFile(null);
      setLocalPreview(null);
      return;
    }

    const file = files[0];
    const allowed = ['image/png', 'image/jpeg', 'image/svg+xml'];
    const okType = allowed.includes(file.type) || /\.(png|jpe?g|svg)$/i.test(file.name);
    if (!okType) {
      setError('Use a PNG, JPEG, or SVG logo.');
      e.target.value = '';
      setLocalFile(null);
      setLocalPreview(null);
      return;
    }

    if (file.size > 2 * 1024 * 1024) {
      setError('The selected file exceeds the 2 MB limit.');
      e.target.value = '';
      setLocalFile(null);
      setLocalPreview(null);
      return;
    }

    setLocalFile(file);
    setLocalPreview(URL.createObjectURL(file));
  };

  const handleUpload = async () => {
    if (!localFile) return;
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const formData = new FormData();
      formData.append('file', localFile);
      const res = await authFetch('/api/organizations/current/branding/logo', {
        method: 'PUT',
        body: formData,
      });
      const data = await res.json().catch(() => null);
      if (!res.ok) {
        throw new Error(data?.detail || data?.message || 'Failed to upload logo.');
      }
      const saved = data as WorkspaceLogoMetadata;
      setLocalPreview(null);
      setLocalFile(null);
      if (fileInputRef.current) fileInputRef.current.value = '';
      await loadLogo({ current: false });
      onLogoChange?.(saved.hasLogo, saved.revision);
      setNotice('Workspace logo saved. It now appears in the sidebar and header.');
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to upload logo.');
    } finally {
      setBusy(false);
    }
  };

  const handleRemove = async () => {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const res = await authFetch('/api/organizations/current/branding/logo', { method: 'DELETE' });
      const data = await res.json().catch(() => null);
      if (!res.ok) {
        throw new Error(data?.detail || data?.message || 'Failed to remove logo.');
      }
      const saved = data as WorkspaceLogoMetadata;
      setSavedImageUrl(null);
      setLocalPreview(null);
      setLocalFile(null);
      if (fileInputRef.current) fileInputRef.current.value = '';
      await loadLogo({ current: false });
      onLogoChange?.(false, saved.revision);
      setNotice('Workspace logo removed. The default mark is shown until you add another.');
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to remove logo.');
    } finally {
      setBusy(false);
    }
  };

  const displayedImage = localPreviewUrl || imageUrl;

  return (
    <div className="space-y-4 rounded-2xl border border-[var(--border-subtle)] p-4">
      <div>
        <h4 className="text-sm font-semibold text-[var(--text-main)] flex items-center gap-2">
          <ImageIcon className="h-4 w-4" /> Workspace logo
        </h4>
        <p className="text-xs text-[var(--text-muted)] mt-1">
          Shown in the sidebar and header for this workspace. Each workspace can use its own mark.
        </p>
      </div>

      {error && (
        <p role="alert" className="flex items-center gap-2 text-xs text-rose-500">
          <AlertCircle className="h-4 w-4 shrink-0" /> {error}
        </p>
      )}
      {notice && <p role="status" className="text-xs text-emerald-600">{notice}</p>}

      <div className="flex flex-col sm:flex-row items-start sm:items-center gap-4">
        <div className="flex items-center justify-center w-40 h-20 rounded-xl border border-dashed border-[var(--border-subtle)] bg-[var(--bg-subtle)] overflow-hidden p-2">
          {displayedImage ? (
            <img
              src={displayedImage}
              alt="Workspace logo preview"
              className="max-h-full max-w-full object-contain"
            />
          ) : (
            <span className="text-[11px] text-[var(--text-muted)] text-center">No logo</span>
          )}
        </div>

        <div className="flex-1 space-y-2">
          {localPreviewUrl && (
            <p className="text-xs text-amber-600 font-medium">
              Local preview (not yet saved). Click &quot;{logo?.hasLogo ? 'Replace logo' : 'Upload logo'}&quot; to save.
            </p>
          )}

          {canManage ? (
            <div className="space-y-2">
              <input
                ref={fileInputRef}
                type="file"
                accept="image/png,image/jpeg,image/svg+xml,.svg"
                disabled={busy}
                onChange={handleFileChange}
                className="block w-full text-xs text-[var(--text-muted)] file:mr-3 file:py-1.5 file:px-3 file:rounded-xl file:border-0 file:text-xs file:font-semibold file:bg-[var(--bg-main)] file:text-[var(--text-main)] hover:file:bg-[var(--bg-subtle)]"
              />
              <p className="text-[11px] text-[var(--text-muted)]">
                PNG, JPEG, or SVG, up to 2 MB.
              </p>
              <div className="flex flex-wrap gap-2 pt-1">
                {localFile && (
                  <button
                    type="button"
                    className="btn-primary !h-8 !px-3 text-xs"
                    disabled={busy}
                    onClick={() => void handleUpload()}
                  >
                    <Upload className="mr-1 inline h-3.5 w-3.5" />
                    {logo?.hasLogo ? 'Replace logo' : 'Upload logo'}
                  </button>
                )}
                {logo?.hasLogo && !localFile && (
                  <button
                    type="button"
                    className="rounded-xl border border-rose-300 px-3 py-1.5 text-xs text-rose-600 hover:bg-rose-50 dark:border-rose-800 dark:hover:bg-rose-950"
                    disabled={busy}
                    onClick={() => void handleRemove()}
                  >
                    <Trash2 className="mr-1 inline h-3.5 w-3.5" />
                    Remove logo
                  </button>
                )}
              </div>
            </div>
          ) : (
            <p className="text-xs text-[var(--text-muted)]">Owners and admins can add a workspace logo.</p>
          )}
        </div>
      </div>
    </div>
  );
}
