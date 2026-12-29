# Cooldown website

Plain HTML and CSS without a build step. Any static host can serve this folder.

## Before it goes live

- Fill in everything in square brackets. `grep -rn '\[[A-Z ]*\]' --include=*.html .` must find nothing.
- Let a lawyer read `privacy`, `terms` and `refunds`. They are drafts that describe how the app and server work.
- Check that `support@cooldown.gg` works, and that the price matches the one in Stripe.
- The download button needs a [GitHub release](https://github.com/Chris020206/Cooldown/releases). Pushing a version tag such as `v0.3.0` makes one, see `.github/workflows/release.yml`.

`app.webp` is made from `website.png` in the screenshots that CI saves. Set `SITE_URL` of the server to this website, because people return to `/checkout/success`, `/checkout/canceled` and `/account`.
