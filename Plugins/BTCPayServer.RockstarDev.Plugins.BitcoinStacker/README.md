# Bitcoin Stacker, Plugin for BTCPay Server

This plugin is designed to automatically place a Bitcoin orders on supported exchanges (Strike for start),
based on the data on fiat income on supported platforms (Stripe for start).

## Strike API key permissions

Create the Strike API key with these scopes:

| Scope | Endpoint | Used for |
| --- | --- | --- |
| `partner.payment-method.bank.read` | `GET /v1/payment-methods/bank` | Validating the key and finding the linked ACH bank account when settings are saved |
| `partner.deposit.manage` | `POST /v1/deposits`, `GET /v1/deposits/{id}` | Starting the ACH deposit for an order and checking its state |
| `partner.currency-exchange-quote.create` | `POST /v1/currency-exchange-quotes` | Quoting the USD to BTC exchange |
| `partner.currency-exchange-quote.execute` | `PATCH /v1/currency-exchange-quotes/{id}/execute` | Executing the purchase |
| `partner.currency-exchange-quote.read` | `GET /v1/currency-exchange-quotes/{id}` | Confirming a submitted conversion completed |
| `partner.balances.read` | `GET /v1/balances` | Buying while a deposit is still pending if the USD balance covers it; balances on the page |
| `partner.rates.ticker` | `GET /v1/rates/ticker` | BTC price for the profit summary on the page |

The first five are required. Without `partner.balances.read`, an order with a pending deposit waits for
the deposit to complete; without `partner.rates.ticker`, the page shows no profit summary. No send,
payout or withdrawal scope is needed: the plugin never moves funds out of Strike.

The Strike account must already have an ACH bank account linked; when settings are saved without a
payment method, the plugin picks the first ACH account.

## Interrupted operations

Requires BTCPay Server 2.5.0 or later. Deposits and conversions are claimed in the database before contacting
Strike, with idempotency keys on creation requests. A timeout, restart or failed database save never starts
another deposit or purchase for the same order. State resets are disabled.

`DepositSubmitting`, `ConversionSubmitting` and `ReviewRequired` orders may need manual checking in Strike.
Do not create a replacement until you have confirmed whether the original operation happened. The heartbeat
can refresh a conversion whose quote ID was saved, using a read request only. An accepted conversion remains
pending until Strike reports completion. Older orders with an attempted operation in their logs are also
held for review instead of being retried after upgrading.

## License

https://github.com/rockstardev/BTCPayServerPlugins.RockstarDev/blob/master/LICENSE
