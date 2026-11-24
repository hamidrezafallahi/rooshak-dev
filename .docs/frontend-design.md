# Frontend theme contract

The admin theme dashboard is the source of truth for storefront styling. Read this before editing UI.

## Data path

`BackEnd/Application/Dtos/ThemeSettingDtos.cs` defines the editable fields and `FrontEnd/components/templates/admin/themeSettings/themeStudio.tsx` edits them. The API is `BackEnd/Api/Controllers/ThemeSettingsController.cs`. `FrontEnd/lib/theme.ts` fetches `/ThemeSettings/active` with a 60 second cache and the `themeSettings` tag, validates settings, and emits root variables. `FrontEnd/app/[locale]/layout.tsx` injects those variables into the document head and sets RTL for Persian. The admin editor and theme gallery call `refreshStorefrontTheme` in `FrontEnd/components/templates/admin/themeSettings/api.ts` to request cache invalidation after successful saves/activation. `FrontEnd/style/globals.css` defines fallbacks and derived tokens. Inspect `FrontEnd/lib/fontCatalog.ts`, `FrontEnd/lib/typography.ts`, `FrontEnd/postcss/font-scale.cjs`, and `FrontEnd/tailwind.config.ts` before changing typography.

## Backend to CSS mapping

| ThemeSettingDto fields | Runtime CSS variables | Usage |
| --- | --- | --- |
| PrimaryColor, SecondaryColor, HighlightColor, NeutralColor | --primary-color, --secondary-color, --highlight-color, --neutral-color | Brand and accents |
| SuccessColor, ErrorColor, WarningColor, InfoColor | --success-color, --error-color, --warning-color, --info-color | Semantic status |
| SurfaceColor | --store-surface, --store-surface-solid | Main storefront surface |
| SurfaceMutedColor | --store-surface-muted | Alternate surface |
| BorderColor | --store-border | Dividers |
| TextColor | --store-text, --store-border-strong | Main text and strong rules |
| TextMutedColor | --store-text-muted | Secondary text |
| FontFamily, HeadingFontFamily | --font-body, --font-display | Body and display fonts |
| BodyTextSize, BodyTextSizePx, HeadingTextSize, HeadingTextSizePx | --text-scale, --heading-scale | Typography scales |
| BodyFontWeight, HeadingFontWeight | --weight-shift, --heading-weight-shift | Relative weight |

Colors reach CSS only as six-digit hex values; fonts must match the validated catalog, and sizes and weights are normalized by typography helpers. The body preset scales are small 0.875, medium 1, large 1.125, or a custom 12–24px value relative to 16px. Heading presets are 0.85, 1, 1.15, or a custom 24–120px value relative to 60px. Weights are 100–900 in steps of 100, shifted relative to the design weight of 400. Heading elements and `.font-display` use the heading scale and weight; other text uses body settings. The PostCSS font transform applies these shifts to fixed declarations, including generated Tailwind utilities, so do not apply a second manual scale. Its `font-size` handler deliberately skips declarations already containing CSS variables; use normal text utilities for scale-aware sizes.

The admin color groups and contrast checks are defined in `FrontEnd/components/templates/admin/themeSettings/palette.ts`. Storefront colors are `--store-*` variables; the admin shell also defines `--admin-*` variables and its own palette. The predefined `[data-theme]` selectors are local fallbacks; the server's `:root:root` theme variables can override them. Test an active backend palette and a dark-mode page together before assuming the default dark palette wins.

## Rules for every frontend change

1. Trace a setting from DTO and editor through themeToCss, fallback variables, Tailwind config, and the component. When adding a setting, update each layer and this guide.
2. Use semantic Tailwind utilities backed by runtime variables: `bg-store-surface`, `bg-store-muted`, `text-store-text`, `text-store-subtle`, `border-store-border`, `bg-primary`, `font-body`, and `font-display`. `bg-background` and `text-foreground` also resolve to store tokens. Where a utility is missing, use `bg-[var(--store-surface)]`, `text-[var(--store-text)]`, `border-[var(--store-border)]`, or the corresponding CSS variable. Avoid fixed palette values in theme-sensitive UI. A fixed exhibition page palette is an intentional exception and must stay visually isolated.
3. Use Tailwind for static layout, spacing, responsive behavior, radii, and transitions. Retain CSS for tokens, complex shared selectors, animations, and browser-specific rules. Use color-mix with a runtime token for translucent states.
4. Keep storefront `--store-*` surfaces and text separate from admin `--admin-*` tokens. Use `--font-body` for body and `--font-display` for titles. Theme colors are hex CSS values, so do not wrap them in `hsl(var(...))`. Check hover, focus, disabled states, contrast, RTL, and small screens with two different palettes and changed font sizes and families.
5. Build the frontend and verify an admin change updates the component after cache revalidation without a source edit.
