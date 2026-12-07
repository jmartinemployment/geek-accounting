import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { WorkspaceLogoSection } from '../src/components/WorkspaceLogoSection';

const { authFetch } = vi.hoisted(() => ({
  authFetch: vi.fn(),
}));

vi.mock('../src/auth/AuthContext', () => ({
  useAuth: () => ({ authFetch }),
}));

const mockRevoke = vi.fn();
const mockCreate = vi.fn((_blob: Blob | File) => 'blob:mock-url-' + Math.random().toString(36).slice(2));

beforeEach(() => {
  global.URL.createObjectURL = mockCreate;
  global.URL.revokeObjectURL = mockRevoke;
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

const emptyLogo = {
  hasLogo: false,
  revision: 0,
  contentType: null,
  byteCount: null,
  maxUploadBytes: 2 * 1024 * 1024,
};

describe('WorkspaceLogoSection', () => {
  it('renders an empty workspace logo upload', async () => {
    authFetch.mockResolvedValueOnce({
      ok: true,
      json: async () => emptyLogo,
    });

    render(<WorkspaceLogoSection canManage={true} />);

    expect(screen.getByText('Workspace logo')).toBeTruthy();
    expect(screen.getByText('No logo')).toBeTruthy();
    await waitFor(() =>
      expect(authFetch).toHaveBeenCalledWith('/api/organizations/current/branding/logo')
    );
  });

  it('shows a saved logo from the branding image endpoint', async () => {
    authFetch.mockImplementation(async (url: string) => {
      if (url === '/api/organizations/current/branding/logo') {
        return {
          ok: true,
          json: async () => ({ ...emptyLogo, hasLogo: true, revision: 2 }),
        };
      }
      if (String(url).startsWith('/api/organizations/current/branding/logo/image')) {
        return {
          ok: true,
          blob: async () => new Blob(['<svg></svg>'], { type: 'image/svg+xml' }),
        };
      }
      return { ok: false };
    });

    render(<WorkspaceLogoSection canManage={true} />);

    await waitFor(() => {
      const img = screen.getByAltText('Workspace logo preview') as HTMLImageElement;
      expect(img.src).toContain('blob:mock-url');
    });
  });

  it('rejects a file that is not an image before upload', async () => {
    authFetch.mockResolvedValue({
      ok: true,
      json: async () => emptyLogo,
    });

    render(<WorkspaceLogoSection canManage={true} />);
    await waitFor(() => expect(authFetch).toHaveBeenCalled());

    const input = document.querySelector('input[type="file"]') as HTMLInputElement;
    const file = new File(['not-an-image'], 'notes.txt', { type: 'text/plain' });
    fireEvent.change(input, { target: { files: [file] } });

    expect(screen.getByText('Use a PNG, JPEG, or SVG logo.')).toBeTruthy();
    expect(authFetch.mock.calls.some((call: unknown[]) => call[1]?.method === 'PUT')).toBe(false);
  });
});
