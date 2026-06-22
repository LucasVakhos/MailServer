
IMAP + CLUSTER FULL UPGRADE

Added:
- Real TCP IMAP server (async skeleton)
- Cluster node registry
- Mail replication service stub

Next:
- real IMAP parsing on TCP layer
- mailbox replication consistency
- distributed queue (Raft-like later)
