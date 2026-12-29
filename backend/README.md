# Cooldown backend

Accounts, computers and subscriptions. FastAPI, PostgreSQL and Stripe.

The server never receives app names, lock history or unlock reasons. It stores the email address, a hash of each computer's id, the computer's name, the subscription status and coarse account events.

## How it works

- **Accounts** are confirmed with an 8 digit code by email. A confirmed account gets a 14 day trial without a card.
- **Sign-in** gives a 15 minute access token and a refresh token that changes on every use. An account can use 3 computers.
- **Entitlements**: `GET /v1/entitlement` returns a signed token that the app can check offline for up to 72 hours. It never outlasts a trial or a canceled subscription.
- **Payments** go through Stripe Checkout and the Stripe customer portal. Webhooks only tell the server to read the current state from Stripe, so late or repeated events do no harm. Access continues while Stripe retries a failed payment.
- **Privacy**: people can export (`GET /v1/me/export`) and delete (`POST /v1/me/delete`) their account. Deleting cancels the subscription first.

## Run it locally

Needs Python 3.13 and PostgreSQL.

```sh
cd backend
python -m venv .venv && . .venv/bin/activate   # Windows: .venv\Scripts\activate
pip install -e ".[dev]"
cp .env.example .env                            # fill in DATABASE_URL and SIGNING_KEY
python -m alembic upgrade head
python -m uvicorn app.main:app --reload
```

The API documentation is then on http://localhost:8000/docs. Codes that would be mailed are in the log.

## Test it

```sh
docker run -d -p 5432:5432 -e POSTGRES_PASSWORD=postgres postgres:17
docker run -d -p 12111:12111 stripe/stripe-mock
export TEST_DATABASE_URL=postgresql://postgres:postgres@localhost:5432/postgres
export STRIPE_MOCK_URL=http://localhost:12111
ruff check . && ruff format --check . && pytest
```

The tests empty the database in `TEST_DATABASE_URL`.

The desktop app has its own tests against a running server, in `src/Cooldown.Account.Tests`. Start the server in development mode, set `COOLDOWN_TEST_API` to its address and `COOLDOWN_TEST_API_LOG` to a file with its log, and run `dotnet test src/Cooldown.Account.Tests`.

## Deploy it

Build the `Dockerfile`. It applies database migrations and then starts the server.

1. Set the variables in `.env.example`, with `ENVIRONMENT=production`. The server refuses to start if one is missing.
2. Set `FORWARDED_ALLOW_IPS` to the host's proxy, or `*` if only that proxy can reach the server. Otherwise everyone shares one address in the rate limits.
3. In Stripe, activate [Managed Payments](https://docs.stripe.com/payments/managed-payments/set-up), which makes Stripe the seller that handles VAT. Create a product with the tax code `txcd_10103100` (downloaded software subscription for personal use) and a monthly price. Turn on the customer portal, and add a webhook to `https://<server>/v1/stripe/webhook` for all `customer.subscription.*` events.
4. Build the app for this server: set the environment variables `COOLDOWN_API_URL` (`https://<server>/`) and `COOLDOWN_API_PUBLIC_KEY` (the answer of `/v1/public-key` without its first and last line, on one line) and run `installer/build.ps1`. A build without them has no accounts.
5. Run `python -m app.cleanup` once a day. It deletes expired codes and tokens, unconfirmed accounts after 7 days and account events after a year.
