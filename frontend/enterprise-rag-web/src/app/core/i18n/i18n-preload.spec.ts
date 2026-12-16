import { ApplicationInitStatus, ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { MatPaginatorIntl } from '@angular/material/paginator';
import {
  Translation,
  TranslocoLoader,
  TranslocoService,
  provideTransloco,
} from '@jsverse/transloco';
import { Injectable } from '@angular/core';
import { delay, of } from 'rxjs';
import type { MockInstance } from 'vitest';
import ar from '../../../assets/i18n/ar.json';
import en from '../../../assets/i18n/en.json';
import { TranslatedPaginatorIntl } from '../../shared/translated-paginator-intl';
import { SUPPORTED_LANGUAGES } from './language.service';
import { provideI18nPreload } from './i18n.providers';

/** Slow loader (like the HTTP one): the file arrives after a macrotask, never synchronously. */
@Injectable()
class SlowLoader implements TranslocoLoader {
  getTranslation(lang: string) {
    return of((lang === 'ar' ? ar : en) as Translation).pipe(delay(20));
  }
}

@Component({
  selector: 'app-host',
  template: '',
  providers: [{ provide: MatPaginatorIntl, useClass: TranslatedPaginatorIntl }],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
class Host {
  readonly intl = inject(MatPaginatorIntl);
}

function configure(preload: boolean) {
  TestBed.configureTestingModule({
    providers: [
      // prodMode false: Transloco logs "Missing translation" like the dev server does.
      provideTransloco({
        config: {
          availableLangs: [...SUPPORTED_LANGUAGES],
          defaultLang: 'en',
          fallbackLang: 'en',
          prodMode: false,
        },
        loader: SlowLoader,
      }),
      ...(preload ? [provideI18nPreload()] : []),
    ],
  });
}

describe('i18n preload', () => {
  let warn: MockInstance<typeof console.warn>;
  beforeEach(() => {
    localStorage.removeItem('lang');
    warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
  });
  afterEach(() => {
    localStorage.removeItem('lang');
    warn.mockRestore();
  });

  it('AppInitializer_PreloadsActiveLanguage', async () => {
    localStorage.setItem('lang', 'ar');
    configure(true);
    await TestBed.inject(ApplicationInitStatus).donePromise;

    const transloco = TestBed.inject(TranslocoService);
    expect(transloco.getActiveLang()).toBe('ar');
    expect(transloco.translate('kb.paginator.next')).toBe(
      (ar as unknown as { kb: { paginator: { next: string } } }).kb.paginator.next,
    );
  });

  it('PaginatorIntl_UsesPreloadedTranslations', async () => {
    configure(true);
    await TestBed.inject(ApplicationInitStatus).donePromise;

    const intl = TestBed.createComponent(Host).componentInstance.intl;

    expect(intl.nextPageLabel).toBe('Next page');
    const missing = warn.mock.calls.filter((c: unknown[]) =>
      String(c[0]).includes('Missing translation'),
    );
    expect(missing).toEqual([]);
  });

  it('PaginatorIntl_SwitchToUnloadedLanguage_DoesNotTranslateBeforeTheFileArrived', async () => {
    configure(true);
    await TestBed.inject(ApplicationInitStatus).donePromise;
    const intl = TestBed.createComponent(Host).componentInstance.intl;
    const arNext = (ar as unknown as { kb: { paginator: { next: string } } }).kb.paginator.next;

    TestBed.inject(TranslocoService).setActiveLang('ar');
    await vi.waitFor(() => expect(intl.nextPageLabel).toBe(arNext));

    const missing = warn.mock.calls.filter((c: unknown[]) =>
      String(c[0]).includes('Missing translation'),
    );
    expect(missing).toEqual([]);
  });

  it('PaginatorIntl_WithoutPreload_WarnsAtFirstEmit (guards the test above)', async () => {
    configure(false);
    await TestBed.inject(ApplicationInitStatus).donePromise;

    TestBed.createComponent(Host);

    const missing = warn.mock.calls.filter((c: unknown[]) =>
      String(c[0]).includes('Missing translation'),
    );
    expect(missing.length).toBeGreaterThan(0);
  });
});
