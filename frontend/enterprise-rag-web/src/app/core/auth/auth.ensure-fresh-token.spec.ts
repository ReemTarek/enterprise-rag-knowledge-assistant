import { AuthTestBed, problem, setupAuthTesting, tokenResponse } from './auth.testing';
import { PROBLEM_TYPES } from '../api/problem-details';

const NOW = Date.parse('2026-12-17T12:00:00Z');
const iso = (ms: number) => new Date(ms).toISOString();

describe('AuthService.ensureFreshToken', () => {
  let t: AuthTestBed;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(NOW);
    t = setupAuthTesting();
  });
  afterEach(() => {
    t.ctrl.verify();
    vi.useRealTimers();
  });

  const session = (expiresInMs: number, token = 'access-1') =>
    t.store.setSession({ ...tokenResponse(token), expiresAtUtc: iso(NOW + expiresInMs) });

  it('EnsureFreshToken_ValidLongEnough_DoesNotRefresh', () => {
    session(10 * 60_000);
    let done = false;
    t.auth.ensureFreshToken(60_000).subscribe({ complete: () => (done = true) });
    expect(done).toBe(true);
    t.ctrl.expectNone('/api/auth/refresh');
  });

  it('EnsureFreshToken_NearExpiry_RefreshesOnce_SingleFlight', () => {
    session(30_000);
    const results: string[] = [];
    t.auth.ensureFreshToken(60_000).subscribe({ complete: () => results.push('a') });
    t.auth.ensureFreshToken(60_000).subscribe({ complete: () => results.push('b') });
    const req = t.ctrl.expectOne('/api/auth/refresh');
    req.flush({ ...tokenResponse('access-2'), expiresAtUtc: iso(NOW + 15 * 60_000) });
    expect(results.sort()).toEqual(['a', 'b']);
    expect(t.store.getAccessToken()).toBe('access-2');
  });

  it('EnsureFreshToken_RefreshFailure_Errors', () => {
    session(1_000);
    let status = 0;
    t.auth
      .ensureFreshToken(60_000)
      .subscribe({ error: (e: { status: number }) => (status = e.status) });
    t.ctrl
      .expectOne('/api/auth/refresh')
      .flush(problem(401, PROBLEM_TYPES.unauthorized), { status: 401, statusText: 'Unauthorized' });
    expect(status).toBe(401);
  });
});
