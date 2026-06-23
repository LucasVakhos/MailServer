
Distributed Persistence + Crash Recovery

Added:
- Write-Ahead Log (WAL)
- Snapshot storage
- Crash recovery replay engine

Flow:
1. Every RAFT entry -> WAL
2. Periodic snapshot -> compact state
3. On crash -> load snapshot + replay WAL

Next:
- log compaction
- multi-node snapshot sync
- leader log consistency repair
