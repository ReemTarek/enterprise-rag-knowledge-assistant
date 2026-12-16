import { HttpClient } from '@angular/common/http';
import { Injectable, inject, isDevMode, provideAppInitializer } from '@angular/core';
import {
  Translation,
  TranslocoLoader,
  TranslocoService,
  provideTransloco,
} from '@jsverse/transloco';
import { Observable, firstValueFrom, timeout } from 'rxjs';
import { LanguageService, SUPPORTED_LANGUAGES } from './language.service';

@Injectable({ providedIn: 'root' })
export class TranslocoHttpLoader implements TranslocoLoader {
  private readonly http = inject(HttpClient);

  getTranslation(lang: string): Observable<Translation> {
    return this.http.get<Translation>(`/assets/i18n/${lang}.json`);
  }
}

/** Requires provideHttpClient() elsewhere in the app config. */
export const provideI18n = () =>
  provideTransloco({
    config: {
      availableLangs: [...SUPPORTED_LANGUAGES],
      defaultLang: 'en',
      fallbackLang: 'en',
      reRenderOnLangChange: true,
      prodMode: !isDevMode(),
    },
    loader: TranslocoHttpLoader,
  });

/** Upper bound for the first language file; a dead server must not block start-up (the app then renders keys). */
export const PRELOAD_TIMEOUT_MS = 5000;

/**
 * Loads the active language before the first render. Without it, components created at start-up (e.g. the paginator
 * intl) translate before the file arrived: "Missing translation" warnings and untranslated first labels.
 * Never errors: on a failed or slow load the app starts anyway (Transloco retries when a language is requested again).
 */
export const provideI18nPreload = () =>
  provideAppInitializer(async () => {
    inject(LanguageService).init();
    const transloco = inject(TranslocoService);
    try {
      await firstValueFrom(
        transloco.load(transloco.getActiveLang()).pipe(timeout({ first: PRELOAD_TIMEOUT_MS })),
      );
    } catch {
      // Offline/slow/failed: start up without translations rather than hang.
    }
  });
