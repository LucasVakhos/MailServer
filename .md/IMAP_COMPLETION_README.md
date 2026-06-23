# GH.MailServer IMAP Completion Layer

Added production-oriented IMAP handlers:

- UID FETCH
- UID STORE
- UID SEARCH
- COPY
- MOVE
- EXPUNGE
- IDLE
- GETQUOTA / GETQUOTAROOT
- persistent message flags via `.flags.json` sidecars
- ModSeq tracking

Also fixed the Visual Studio Razor design-time `Cluster` conflict by renaming `Cluster.razor` to `ClusterPage.razor` and removing the duplicate `Components/Pages/Cluster` folder.
