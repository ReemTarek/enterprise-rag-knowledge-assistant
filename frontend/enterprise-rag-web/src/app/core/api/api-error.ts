import { HttpErrorResponse } from '@angular/common/http';
import {
  NETWORK_ERROR_TYPE,
  PROBLEM_TYPES,
  ProblemDetails,
  problemTypeForStatus,
} from './problem-details';

/**
 * The only error type API calls surface. Built from the response's ProblemDetails (or a synthetic one for empty,
 * non-JSON and network failures). Holds no request data: never headers, never the access token.
 */
export class ApiError extends Error {
  readonly status: number;
  readonly type: string;
  readonly title: string;
  readonly correlationId?: string;
  readonly errors?: Record<string, string[]>;
  readonly code?: string;
  readonly existingDocumentId?: string;
  readonly problem: ProblemDetails;
  readonly isPasswordChangeRequired: boolean;

  constructor(problem: ProblemDetails) {
    super(problem.title || `HTTP ${problem.status}`);
    this.name = 'ApiError';
    this.problem = problem;
    this.status = problem.status;
    this.type = problem.type;
    this.title = problem.title;
    this.correlationId = problem.correlationId;
    this.errors = problem.errors;
    this.code = problem.code;
    this.existingDocumentId = problem.existingDocumentId;
    this.isPasswordChangeRequired = problem.type === PROBLEM_TYPES.passwordChangeRequired;
  }
}

const isRecord = (v: unknown): v is Record<string, unknown> =>
  typeof v === 'object' && v !== null && !Array.isArray(v);
const str = (v: unknown): string | undefined =>
  typeof v === 'string' && v.length > 0 ? v : undefined;

function validationErrors(v: unknown): Record<string, string[]> | undefined {
  if (!isRecord(v)) return undefined;
  const out: Record<string, string[]> = {};
  for (const [field, messages] of Object.entries(v)) {
    if (!Array.isArray(messages) || !messages.every((m) => typeof m === 'string')) return undefined;
    out[field] = messages as string[];
  }
  return out;
}

/**
 * A request made with `responseType: 'blob'` delivers even its error body as a Blob. This reads that Blob as text and,
 * when it is JSON, returns the same response with the parsed body so toApiError can recover code/correlationId.
 * Anything else (not a Blob, unreadable, not JSON) is returned unchanged.
 */
export async function parseBlobError(response: HttpErrorResponse): Promise<HttpErrorResponse> {
  if (!(response.error instanceof Blob)) return response;
  try {
    const parsed: unknown = JSON.parse(await response.error.text());
    return new HttpErrorResponse({
      error: isRecord(parsed) ? parsed : null,
      headers: response.headers,
      status: response.status,
      statusText: response.statusText,
      url: response.url ?? undefined,
    });
  } catch {
    return new HttpErrorResponse({
      error: null,
      headers: response.headers,
      status: response.status,
      statusText: response.statusText,
      url: response.url ?? undefined,
    });
  }
}

/** Statuses a proxy/gateway uses when the upstream API is down or unreachable. */
const GATEWAY_STATUSES = new Set([502, 503, 504]);

/** Maps any HttpErrorResponse (problem+json, empty body, HTML from a proxy, network failure) to an ApiError. */
export function toApiError(response: HttpErrorResponse): ApiError {
  const headerCorrelationId = str(response.headers?.get('X-Correlation-Id'));

  if (response.status === 0) {
    return new ApiError({
      type: NETWORK_ERROR_TYPE,
      title: 'Network error',
      status: 0,
      correlationId: headerCorrelationId,
    });
  }

  const body = isRecord(response.error) ? response.error : {};
  const isProblem = str(body['type']) !== undefined || str(body['title']) !== undefined;

  // A gateway answering for an unreachable API (dev proxy, reverse proxy) sends its own 502/503/504 page, not a
  // ProblemDetails. For the user that is "cannot reach the server", so it gets the network type; the status is kept
  // (it is not 401/403, so a failed refresh still keeps the session). A ProblemDetails 503 from the API keeps its type.
  if (GATEWAY_STATUSES.has(response.status) && !isProblem) {
    return new ApiError({
      type: NETWORK_ERROR_TYPE,
      title: str(response.statusText) ?? 'Network error',
      status: response.status,
      correlationId: headerCorrelationId,
    });
  }

  return new ApiError({
    type: str(body['type']) ?? problemTypeForStatus(response.status),
    title: str(body['title']) ?? str(response.statusText) ?? `HTTP ${response.status}`,
    status: response.status,
    detail: str(body['detail']),
    correlationId: str(body['correlationId']) ?? headerCorrelationId,
    errors: validationErrors(body['errors']),
    code: str(body['code']),
    existingDocumentId: str(body['existingDocumentId']),
  });
}
