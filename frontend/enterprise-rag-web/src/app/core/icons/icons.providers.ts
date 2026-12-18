import { inject, provideAppInitializer } from '@angular/core';
import { MatIconRegistry } from '@angular/material/icon';

/**
 * Icons are ligature text in a self-hosted font (`@fontsource/material-symbols-outlined`, see src/styles/_fonts.scss).
 * Without this, `<mat-icon>` would use the Material Icons class `material-icons` (a font this app does not ship).
 * `mat-ligature-font` marks the font set as ligature based (needed for the `fontIcon` attribute).
 */
export const provideAppIcons = () =>
  provideAppInitializer(() => {
    inject(MatIconRegistry).setDefaultFontSetClass(
      'material-symbols-outlined',
      'mat-ligature-font',
    );
  });
