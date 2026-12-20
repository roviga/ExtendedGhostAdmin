# Sicherheit

Dieses Projekt verwaltet Zugangsdaten (Ghost Admin-API-Schlüssel, Passwörter, Tokens). Bitte melde Sicherheitslücken
nicht als öffentliches Issue.

Melde sie stattdessen über die private Sicherheitsmeldung von GitHub (Tab „Security“ → „Report a vulnerability“).
Diese Funktion muss im Repository aktiviert sein.

Bitte beschreibe das Problem, die betroffene Version und die Schritte zum Nachvollziehen.

## Hinweise für den Betrieb

- Ändere das Standardpasswort in `AppSettings:Password` (appsettings.json oder Umgebungsvariable `AppSettings__Password`).
  Solange es gilt, schreibt die App beim Start eine Warnung ins Protokoll.
- Die Datei `ghost-instances.json` enthält Schlüssel im Klartext. Sie darf nicht in ein Repository und nicht auf
  öffentlich erreichbare Pfade gelangen.
- Die App sollte nur über HTTPS oder in einem geschützten Netz betrieben werden.
