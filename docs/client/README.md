# Native Client operation

[Client operation](CLIENT.md) covers installation, REST enrollment and the separate native HTTP/2 gateway. [Recovery](CLIENT_INSTALLER_RECOVERY.md) and [outage resilience](CLIENT_OUTAGE_RESILIENCE.md) cover existing installations.

- [Native Client](CLIENT.md)
- [Client installer recovery audit](CLIENT_INSTALLER_RECOVERY.md)
- [Native client outage recovery](CLIENT_OUTAGE_RESILIENCE.md)
- [Native renewal findings and installed-host check](CLIENT_RENEWAL_DIAGNOSTICS.md)
- [Gateway connectivity deployment and acceptance](GATEWAY_CONNECTIVITY_HARDENING.md)
- [Services inventory and refresh](client-services-inventory.md)
- [Sensor protocol, Client versions and private probe recovery](../operations/SENSORS.md#client-versions-and-private-probes)
- [Software inventory, estate intelligence, API and MCP](software-inventory.md)
- [Windows computer use](computer-use.md): optional pinned driver, native fallback, exact interactive-session targeting and owner-run canary acceptance.

Native Client diagnostics use the shared [logging Options/environment
contract](../deployment/CONFIGURATION.md#diagnostic-logging-and-docker-retention),
including a Warning default, category opt-ins, startup validation and restart
semantics. Command/task and terminal output remain product data.
