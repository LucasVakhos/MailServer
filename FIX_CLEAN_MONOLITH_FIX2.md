# Fix clean monolith fix2

Fixed:
- removed duplicate Components/Pages/Cluster folder that conflicted with Cluster.razor
- kept ClusterPanel pages under /cluster/control, /cluster/nodes, /cluster/realtime
- replaced GH.MailServer.Search references with GH.MailServer.Web.Services.Search
- added MailIndex/SearchService inside Web project
- simplified SecurityExtensions to remove options lambda compile issue
