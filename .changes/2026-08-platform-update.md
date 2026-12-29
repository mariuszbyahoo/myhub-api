---
slug: 2026-08-platform-update
kind: Release
audience: AdminOnly
severity: Info
expiresAfterDays: 30
title: Refunds you control, your own AI key, and a safer upload pipeline
---

Here is what changed on your MyHub this month. Nothing below needs anything from you — it is all live
already — but a few of the new settings are worth a look while you have a minute.

### You now decide how refunds work

If you sell to customers in the EU, the law gives them a short window to change their mind about a
digital purchase. MyHub now handles this for you, and you choose how, from **Settings → Cooling-off**:

- **No cooling-off** — the default, and the right answer if you do not sell into the EU. Buyers get
  access immediately and there is no refund window.
- **Delayed access** — the purchase is recorded straight away, but the film unlocks after the window
  closes. Nobody can watch your work and then ask for their money back.
- **Immediate access with a waiver** — the buyer ticks a box confirming they want the film now and
  understand they are giving up the refund right. Access unlocks at once, and MyHub records exactly what
  they agreed to and when, in case you are ever asked.

Buyers who are inside their window see a **Cancel purchase** button on anything they own; you do not have
to process anything by hand. Each purchase remembers the rules it was sold under, so changing this
setting never rewrites what an existing customer was promised.

### Your own AI key for comment moderation

MyHub screens comments before they appear, so you are not policing your own comment section. Until now
that ran on our key. You can now put **your own OpenAI key** in the admin panel instead — the AI spend
sits on your account, and the key is encrypted and never shown back to anyone, including us. There is a
small live indicator next to it: green means moderation is genuinely working right now, not just that a
key was typed in at some point. If you would rather not bother, leave it empty and nothing changes.

### Uploads are harder to break

Large or unusual video files used to be able to tie up the encoder and quietly stall everything queued
behind them. Encoding steps now have firm time limits, so a problem file gives up and reports itself
instead of blocking the queue. Uploads are also checked before they start: file type, size, and how much
storage your instance has left, which means a rejected upload now fails in a second with a clear reason
rather than after a long wait.

### Quieter, safer plumbing

A batch of security work went in around who is allowed to see and do what in the admin area, and around
making sure secrets never appear in any response the browser can read. Your site's HTTPS certificate now
renews through your DNS provider rather than by having the renewal check reach your server, which removes
the most common cause of a certificate quietly failing to renew. And every change to MyHub is now built
and tested automatically before it can reach your instance.

We also fixed a small annoyance: saving a price change now confirms it properly instead of leaving you
wondering whether it took.
