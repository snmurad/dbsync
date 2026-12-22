# dbsync
dbsync keeps the database/objects in a folder inside your repository and a SQL Server database in sync, in both directions. It pulls changes made directly on a server into the repo, and deploys new or changed scripts from the repo to a server in one all-or-nothing transaction. It reduces object comparisons by hand.
