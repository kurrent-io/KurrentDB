---
title: "Automatic updates and restarts on Ubuntu"
index: false
breadcrumb: false
---

Ubuntu enables `unattended-upgrades` by default, which installs security updates daily, at a random time between 06:00 and 07:00 (server local time) on each machine. On Ubuntu 24.04 and later, the `needrestart` tool then [automatically restarts](https://discourse.ubuntu.com/t/needrestart-changes-in-ubuntu-24-04-service-restarts/44671) any systemd service that is still using the previous version of an updated library. EventStoreDB loads some libraries from the operating system (for example ICU, `libicu`), so an update to one of them restarts EventStoreDB.

Each node is patched independently of the others, so nothing prevents several nodes from restarting at the same time, resulting in a loss of quorum.

This applies to EventStoreDB running as a systemd service on the host, regardless of how it was installed.

There are three ways to prevent overlapping restarts. Choose the one that fits how you patch your servers.

### Option 1: Exclude EventStoreDB from automatic restarts (recommended)

Keep automatic security updates enabled, and tell `needrestart` to leave EventStoreDB alone. Create the file `/etc/needrestart/conf.d/eventstore.conf` on every node with the following content:

```perl
# Do not restart EventStoreDB automatically after library updates.
$nrconf{override_rc}{qr(^eventstore\.service$)} = 0;
```

The setting takes effect on the next update run, so there is no need to restart anything. If you run EventStoreDB under a different systemd unit name, change the expression to match it.

With this in place, updates are still installed, but EventStoreDB keeps using the previous version of an updated library until it is next restarted. To pick up the updates, restart the nodes one at a time during a maintenance window:

1. Check which services are waiting for a restart with `sudo needrestart -r l`.
2. Restart a follower node with `sudo systemctl restart eventstore`.
3. Wait until the node has rejoined the cluster and caught up, which you can check on the cluster status page of the embedded UI.
4. Repeat for the remaining followers, and restart the leader last.

### Option 2: Stagger automatic updates across nodes

Keep automatic updates and automatic restarts, but give each node its own fixed update window so that two nodes are never restarted close together. Run `sudo systemctl edit apt-daily-upgrade.timer` on each node and set a different day or time on each one:

```ini
[Timer]
OnCalendar=
OnCalendar=Mon 03:00
RandomizedDelaySec=0
Persistent=false
```

For example, use `Mon 03:00` on the first node, `Tue 03:00` on the second, and `Wed 03:00` on the third. Leave enough time between windows for a node to rejoin the cluster.

`Persistent=false` makes a node that was powered off during its window wait for its next window, rather than installing updates as soon as it starts. Without it, nodes that are started together could restart EventStoreDB together.

With this option no manual restarts are needed and nodes always run the updated libraries. However, restarts still happen unattended, each restart of the leader causes an election, and the cluster has reduced fault tolerance while a node is restarting. Security updates are also installed up to a week after they are released rather than within a day, or later still if a node is powered off during its window.

### Option 3: Disable automatic updates

If you patch your nodes with your own tooling, you can disable automatic updates on the EventStoreDB nodes:

```bash
sudo systemctl disable --now apt-daily-upgrade.timer
```

You are then responsible for installing security updates, one node at a time, waiting for each node to rejoin the cluster before patching the next.

### Check whether a restart was caused by an update

Compare the times EventStoreDB was stopped with the times packages were upgraded:

```bash
journalctl --utc -u eventstore | grep -E 'Stopping|Started'
grep -B1 -A4 'unattended-upgrade' /var/log/apt/history.log
```

A `Stopping eventstore.service` entry within a few seconds of a library upgrade completing means the restart was triggered by the update. Note that the timestamps in `/var/log/apt/history.log` are in the server's local time.
