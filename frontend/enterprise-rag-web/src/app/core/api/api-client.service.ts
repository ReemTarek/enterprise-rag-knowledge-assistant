import { HttpClient, HttpEvent, HttpHeaders, HttpParams, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

type ParamValue = string | number | boolean;

export interface ApiRequestOptions {
  params?: Record<string, ParamValue | readonly ParamValue[]>;
  /** Sent as `If-Match` (optimistic concurrency, e.g. knowledge-base rowversion). */
  ifMatch?: string;
}

/**
 * Thin typed wrapper over HttpClient for `/api/*`. Errors arrive as `ApiError` (mapped by the auth interceptor).
 * Credentials (the refresh cookie, `Path=/api/auth`) are requested explicitly only for `/api/auth/*`.
 */
@Injectable({ providedIn: 'root' })
export class ApiClientService {
  private readonly http = inject(HttpClient);

  get<T>(url: string, options?: ApiRequestOptions): Observable<T> {
    return this.http.get<T>(url, this.options(url, options));
  }

  post<T>(url: string, body: unknown, options?: ApiRequestOptions): Observable<T> {
    return this.http.post<T>(url, body, this.options(url, options));
  }

  put<T>(url: string, body: unknown, options?: ApiRequestOptions): Observable<T> {
    return this.http.put<T>(url, body, this.options(url, options));
  }

  patch<T>(url: string, body: unknown, options?: ApiRequestOptions): Observable<T> {
    return this.http.patch<T>(url, body, this.options(url, options));
  }

  delete<T = void>(url: string, options?: ApiRequestOptions): Observable<T> {
    return this.http.delete<T>(url, this.options(url, options));
  }

  /** Full responses for callers that need headers (e.g. the ETag of a knowledge base). */
  getResponse<T>(url: string, options?: ApiRequestOptions): Observable<HttpResponse<T>> {
    return this.http.get<T>(url, { ...this.options(url, options), observe: 'response' });
  }

  postResponse<T>(
    url: string,
    body: unknown,
    options?: ApiRequestOptions,
  ): Observable<HttpResponse<T>> {
    return this.http.post<T>(url, body, { ...this.options(url, options), observe: 'response' });
  }

  patchResponse<T>(
    url: string,
    body: unknown,
    options?: ApiRequestOptions,
  ): Observable<HttpResponse<T>> {
    return this.http.patch<T>(url, body, { ...this.options(url, options), observe: 'response' });
  }

  putResponse<T>(
    url: string,
    body: unknown,
    options?: ApiRequestOptions,
  ): Observable<HttpResponse<T>> {
    return this.http.put<T>(url, body, { ...this.options(url, options), observe: 'response' });
  }

  /** Multipart upload with progress events (`UploadProgress`, then the final `Response`). Cancel by unsubscribing. */
  postFormWithProgress<T>(
    url: string,
    body: FormData,
    options?: ApiRequestOptions,
  ): Observable<HttpEvent<T>> {
    return this.http.post<T>(url, body, {
      ...this.options(url, options),
      reportProgress: true,
      observe: 'events',
    });
  }

  /** Binary download through the authenticated client (the bearer header, never a token in the URL). */
  getBlob(url: string, options?: ApiRequestOptions): Observable<HttpResponse<Blob>> {
    return this.http.get(url, {
      ...this.options(url, options),
      observe: 'response',
      responseType: 'blob',
    });
  }

  private options(url: string, options?: ApiRequestOptions) {
    let headers = new HttpHeaders();
    if (options?.ifMatch !== undefined) headers = headers.set('If-Match', options.ifMatch);
    return {
      headers,
      params: options?.params ? new HttpParams({ fromObject: options.params }) : undefined,
      withCredentials: url.startsWith('/api/auth/'),
    };
  }
}
