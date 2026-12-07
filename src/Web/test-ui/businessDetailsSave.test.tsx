import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { BusinessDetailsCard } from '../src/components/BusinessDetailsCard';

const { authFetch, puts } = vi.hoisted(() => {
  const puts: unknown[] = [];
  const loaded = {
    legalName: 'Geek @ Your Spot LLC',
    businessEmail: 'contact@geekatyourspot.com',
    businessPhone: '+1 561-526-3512',
    address: { line1: '2025 NW Main Street', line2: null, city: 'Delray Beach', region: 'F', postalCode: null, countryCode: null },
  };
  const authFetch = vi.fn(async (_url: string, init?: RequestInit) => {
    if (init?.method === 'PUT') {
      puts.push(JSON.parse(String(init.body)));
      return { ok: true, json: async () => JSON.parse(String(init.body)) };
    }
    return { ok: true, json: async () => loaded };
  });
  return { authFetch, puts };
});

vi.mock('../src/auth/AuthContext', () => ({
  useAuth: () => ({ user: { firstName: 'Demo', lastName: 'User' }, authFetch }),
}));

afterEach(() => {
  cleanup();
  puts.length = 0;
  authFetch.mockClear();
});

it('saves country from the visible input even when React state did not see the change', async () => {
  render(<BusinessDetailsCard canEdit />);
  const country = await screen.findByLabelText('Country') as HTMLInputElement;
  expect(country.value).toBe('');
  country.value = 'United States';
  fireEvent.submit(country.closest('form')!);
  await waitFor(() => expect(puts.length).toBe(1));
  expect((puts[0] as { address: { countryCode: string } }).address.countryCode).toBe('United States');
  expect(await screen.findByText('Business details saved.')).toBeTruthy();
});
