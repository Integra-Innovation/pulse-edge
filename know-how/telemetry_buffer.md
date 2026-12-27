# Telemetry buffer (store and forward)

Code: `src/Pulse.Edge.Storage/Buffering/`. Goal: keep every reading for up to **7 days** without the cloud, as far as the disk allows, on anything from a Raspberry Pi to a server.

```
poller ─> memory (3-5 s) ─> block files <data dir>/buffer/001796342400.db, …401.db, … ─> cloud
```

- **Memory first.** Rows the cloud takes within the memory time are never written to disk, which is what saves an SD card. Rows still waiting are written together in one transaction. A normal stop writes them too; a power cut loses at most the memory time.
- **Block files.** Each file is a small SQLite database that only grows and is deleted whole:

  ```sql
  CREATE TABLE Frames (Id INTEGER PRIMARY KEY, DataSourceId TEXT, TsMs INTEGER, Metrics TEXT, Qualities TEXT);
  CREATE TABLE Meta   (AckedThrough INTEGER, MinTsMs INTEGER, MaxTsMs INTEGER, Closed INTEGER /* one row */);
  ```

  A new file starts after 2-64 MB (1/256 of the limit) or one hour. "Delivered" is one number, `AckedThrough`, so sending does not rewrite rows. After a crash the last few rows can be sent twice; the cloud treats them as the same readings.
- **When space runs out** the oldest file is deleted: over the size limit, disk nearly full, or older than 7 days. When something else fills the disk, the buffer gives back only what the reserve needs and always keeps 64 MB. A disk check that fails changes nothing. The age rule waits until the clock ran normally for one hour, so a wrong time cannot empty the buffer. Each loss is a `BUFFER_DATA_LOSS` Critical event with the count and time range.
- **A damaged file** is renamed to `.damaged` and reported; the other files are still sent.
- **Refused rows.** Rows the cloud refuses go to `RejectedTelemetry` in `edge.db` with the reason, newest 10,000 kept. A request refused as a whole (400, 413) is cut in half until the bad row is alone. After three single rows in a row, the newest row is tried: if that gets a 400 too, the address is the problem (a proxy, for example), so the rows stay in the buffer and the operator is told. The Buffer page exports or deletes them.
- **Upgrade.** Rows in the old `QueueTelemetry` table move into block files at the first start. If the disk is full then, the edge still starts, the rows stay in the table, and the move is tried again every minute. An older version does not read block files, so let the buffer empty before going back to one.

## Limits

Chosen from the machine; every value can be set on the Buffer page (`PUT /api/buffer/settings`, null = automatic).

| Profile | Machine | Size limit | Keep free | Memory |
|---|---|---|---|---|
| Small | ARM, or under 3 GB memory or 64 GB disk | up to 4 GB | 1 GB | 5 s |
| Standard | everything else | up to 20 GB | 5 GB | 3 s |
| Server | 8+ cores, 16 GB+ memory, 500 GB+ disk | up to 100 GB | 10 GB | 3 s |

The automatic size is a quarter of the free space, up to the profile's limit. The reserve is never more than 5 % of the disk. The memory time is longer than the 2 s the sender pauses when it has nothing to do; shorter, and rows reach the disk while the cloud answers. The Buffer page shows how many days that holds at the measured rate. Rule of thumb: a row of 10 values is about 550 bytes, so 10 sources read every second need about 3.3 GB for 7 days.

## Traps

- One `TelemetryBuffer` per directory per process (`TelemetryBuffer.ForDirectory`). Never open a second one on the same directory in production code.
- In split mode the API and the Agent each write their own files in the same directory. That is why a file is marked `Closed` before it is deleted: on Linux a write to a deleted file succeeds and the data is gone.
- Pollers must never wait for the disk: `Enqueue` only takes the memory lock.
