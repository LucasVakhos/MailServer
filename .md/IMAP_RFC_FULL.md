# IMAP RFC FULL CORE

Includes:

- sequence set parser (1:* , ranges)
- literal parsing {n}
- UIDVALIDITY
- FETCH BODY
- FETCH BODYSTRUCTURE
- STORE FLAGS
- EXPUNGE
- CAPABILITY extended

Next possible upgrades:
- real socket IMAP server
- async streaming BODY[]
- CONDSTORE/QRESYNC state sync
- full RFC3501 compliance layer
