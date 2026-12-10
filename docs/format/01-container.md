# 1. Container and streams

Code: `CompoundFile.cs`, `ContentsCodec.cs`, `CrystalAes.cs`, `QeSessionCodec.cs`.

## The compound file

An `.rpt` file is an OLE2 **Compound File Binary** (MS-CFB): a small file system of
*storages* (folders) and *streams* (files) inside one file, the same container as legacy
`.doc` and `.xls`. `CompoundFile` is a self-contained reader:

- Version 3 (512-byte sectors) and version 4 (4096-byte sectors).
- The FAT (sector chains), with the first 109 FAT sector locations in the header and the
  rest in DIFAT sectors.
- The directory: 128-byte entries chained through the FAT.
- The mini stream (64-byte mini sectors, held in the root entry's stream) for streams below
  the 4096-byte cutoff.
- Loop and runaway-chain guards: a corrupt chain throws `InvalidDataException` and does not
  hang.

Crystal appends non-printable bytes to some stream names, so `CompoundFile.Find` accepts
a full path, a name, or a unique prefix of a name.

## The streams

| Stream | Holds | Encoding |
| --- | --- | --- |
| `Contents` | The report definition: page setup, areas, sections, objects, fields, formulas, groups, summaries, parameters. | Header + AES-CFB + zlib → TSLV records |
| `ReportParametersStream` | The current (last saved) parameter values. | Same as `Contents` when it starts with the header; else plain TSLV |
| `DataSourceManager` | The saved-data directory (record 0x002D) and the field catalog. | Same as `Contents` |
| `SavedRecordsStream` | The saved rows, in batches. | Per-batch AES-CFB + zlib with its own IV (older files: plain zlib) |
| `MemoValuesStream` | Memo (long text) values of the saved rows. | Per-heap AES-CFB + zlib |
| `QESession` | The query engine session: data source, table links, dependencies. | `QENG` header + AES-CFB (another key) + zlib → TSLV |
| `Embedding N/CONTENTS` | The bytes of picture *N* (BMP, JPEG...). | Raw |
| `\x05SummaryInformation` | Standard OLE property set: title, subject, author, comments. | OLE property set (not read yet) |

Reports with subreports carry further storages; the renderer does not read subreports yet
([Known gaps](12-known-gaps.md)).

## `Contents`: header, cipher, compression

```
offset  0      34                                                  end
        +------+---------------------------------------------------+
        |header|  AES-128-CFB ciphertext of a zlib stream          |
        +------+---------------------------------------------------+
```

The first 34 bytes are a TSLV record (10-byte header, 24-byte payload), the **stream
header**. `ContentsCodec.IsEncrypted` recognises it by byte 0 = `0xFC`, bytes 2–3 = `0xFF`,
and bytes 10–11 XOR `0xFF` = `00 01`. A stream that does not start this way is plain TSLV
and is used as it is.

- **IV**: bytes 16..31 of the stream, each XORed with `0xFF`. It differs per file.
- **Key**: a fixed 16-byte key, the same for every report file (in `ContentsCodec.AesKey`). It
  is not a secret; it only obfuscates.
- **Cipher**: AES-128 in CFB-128 mode, as Crystal implements it. Its Rijndael is standard
  except for word order: **each 4-byte group** of the key, of the feedback block going into
  AES and of the keystream coming out is **byte-reversed** around every AES call.
  `CrystalAes` wraps .NET's AES with those swaps.
- **Compression**: the plaintext is a standard zlib stream (RFC 1950). Inflated, it is a
  sequence of TSLV records ([Records](02-records.md)).

`DataSourceManager` and an encrypted `ReportParametersStream` carry the same header and
decode the same way.

## `QESession`

```
0      4               22                    38
+------+---------------+---------------------+--------------------------+
| QENG | version/flags | IV (16 bytes, clear)| AES-128-CFB ciphertext    |
+------+---------------+---------------------+--------------------------+
```

The 4-byte `QENG` magic, 18 bytes of version and flags, the IV in cleartext, then
ciphertext that decrypts with the same word-reversed AES-CFB but **a different key**, and
inflates with zlib to TSLV. It holds the database the report reads: driver, logon, tables and
the SQL of its commands ([Database and SQL commands](14-database.md)).

## The saved-data streams

`SavedRecordsStream` and `MemoValuesStream` have no header. Each batch is encrypted with the
`Contents` key and an IV **built from the batch's metadata**, not read from the file. See
[Saved data](09-saved-data.md).
