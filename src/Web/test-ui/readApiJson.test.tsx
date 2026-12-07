import { describe, expect, it } from 'vitest';
import { readApiJson } from '../src/auth/readApiJson';

describe('readApiJson', () => {
  it('rejects HTML as a missing API instead of parsing it as JSON', async () => {
    const res = new Response('<!doctype html><html><body>Sign in</body></html>', {
      status: 200,
      headers: { 'Content-Type': 'text/html' },
    });
    await expect(readApiJson(res)).rejects.toThrow(/accounting service is not running/i);
  });

  it('rejects a Vercel NOT_FOUND body as a missing API', async () => {
    const res = new Response('The page could not be found\n\nNOT_FOUND\n', {
      status: 404,
      headers: { 'Content-Type': 'text/plain; charset=utf-8' },
    });
    await expect(readApiJson(res)).rejects.toThrow(/accounting service is not running/i);
  });

  it('parses JSON bodies', async () => {
    const res = new Response(JSON.stringify({ message: 'ok' }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
    await expect(readApiJson(res)).resolves.toEqual({ message: 'ok' });
  });
});
