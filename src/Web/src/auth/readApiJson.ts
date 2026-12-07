const API_UNREACHABLE =
  'The accounting service is not running. Sign-in and account creation need the Geek Accounting API behind /api.';

export { API_UNREACHABLE };

export async function readApiJson(res: Response): Promise<any> {
  const contentType = res.headers.get('content-type') || '';
  const text = await res.text();
  const looksHtml =
    /text\/html/i.test(contentType) || /^\s*<!doctype html/i.test(text) || /^\s*<html/i.test(text);
  if (looksHtml) {
    throw new Error(API_UNREACHABLE);
  }
  if (!text) {
    if (res.status === 404 || res.status === 405) {
      throw new Error(API_UNREACHABLE);
    }
    return null;
  }
  try {
    return JSON.parse(text);
  } catch {
    if (res.status === 404 || res.status === 405 || /not[_ ]found/i.test(text)) {
      throw new Error(API_UNREACHABLE);
    }
    throw new Error('The accounting service returned an unexpected response. Try again in a moment.');
  }
}
