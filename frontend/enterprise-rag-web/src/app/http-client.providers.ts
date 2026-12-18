import { provideHttpClient, withInterceptors, withXhr } from '@angular/common/http';
import { authInterceptor } from './core/auth/auth.interceptor';

/**
 * HttpClient with the bearer/refresh interceptor on the XMLHttpRequest backend. Angular's default backend is `fetch`,
 * which cannot report upload progress (the document upload bar would sit at 0 until the response arrives); XHR can,
 * and aborting an XHR on unsubscribe is what cancels an upload.
 */
export const provideAppHttpClient = () =>
  provideHttpClient(withXhr(), withInterceptors([authInterceptor]));
