# 14. Database and SQL commands

Code: `RptDatabase` (reading), `RptCommandText` (placeholders), `NativeQuery` and
`NativeRptEngineOptions` (running the commands).

A report remembers the database it was designed against, the tables it reads and, for SQL
commands (Crystal's **Add Command**), the SQL text itself. Current reports keep all of it in the
`QESession` stream ([Container](01-container.md#qesession)); older ones in a stream called
`Database`, which is not read yet.

## The `QESession` stream

Decrypted and inflated, the stream is one TSLV record (tag 1). Its children are empty records
and one **data source** (tag 2). As everywhere, a record's bytes are XORed with the low byte of
its tag, at every nesting level ([Records](02-records.md)), so a string nested three records
deep is XORed three times by the time it is on disk.

Inside the data source, integers are 32-bit **big-endian** and a string is a u32 byte count that
includes a terminating NUL, then the bytes (Windows-1252) and the NUL. An empty string has a
count of 1, not 0.

```
u32      layout version (2)
string   driver DLL              "crdb_db2cli.dll", "crdb_odbc.dll", ...
string   driver name             "DB2 Unicode", "ODBC (RDO)"
string   server                  data source name or database alias
u32 n    logon properties        n × record 0x09
u32 n    driver capabilities     n × record 0x09
u32 n    tables                  n × record 0x03
...      12 zero bytes in every report seen
```

The **links** are records 0x0A beside the data source, children of the session record, not of
the data source.

### Properties (0x09)

```
u32      property id
string   name                    "DSN", "Database", "User ID", "Password", "Trusted_Connection", ...
string   display name
string   description
record 0x0B
  u32
  record 0x0C
    u32
    u16  variant type            8 text, 11 (0x0B) true/false, 0 empty
    ...  the value               text: a string; true/false: a u16
```

The logon group holds the data source (`DSN` for ODBC, `Database` for the DB2 driver), the user
and, with a 0 (empty) value, `Password`: **the password is never stored**. The capability group
("Can Push Down Sorting", "Quote Prefix", ...) describes the driver and is not needed.

### Tables (0x03)

```
u32      table id
string   table name              "Command", "Command_1", "PTTB_COUNTRY"
string   description             empty for a command
string   qualified name          "Command", or the full name "PARTY.PTTB_COUNTRY"
u32 n    qualifiers              n strings: the schema ("PARTY"); none for a command
u32      kind                    1 database table, 7 command
string   alias                   what fields and links refer to; differs from the table name
                                 when a report uses one table twice ("cat_class", "cat_group")
u16 u16  flags                   flat, linkable
u32 n    columns                 n × record 0x04: u32 field id, string name, then type and size
u32 n    command parameters      n × record 0x07
u32 n    indexes                 n × record 0x08
string   SQL text                empty for a database table
...      flags
```

The field id is numbered across the whole session; links name fields by it.

### Command parameters (0x07)

```
u32      id
string   name                    as the SQL refers to it: {?branchCode}
string   prompt
u32      1
u32      value type              Crystal's FieldValueType: 6 number, 9 date, 11 string, 15 date-time
...      default values and flags
```

The same parameters are also report parameters (0x007A in `Contents`,
[Parameters](10-parameters.md)), which is where their saved values come from.

### Links (0x0A)

One record per pair of linked fields (Database Expert › Links), in big-endian u32s:

```
u32      link id
u32      source field id         a column's field id (above)
u32      target field id
u32      comparison              0x04 =, 0x08 <>, 0x10 <, 0x20 <=, 0x40 >, 0x80 >=
u32      join kind               1 inner, 2 left outer, 4 right outer, 8 full outer
u32      enforced                (schema 0x0901 and later)
```

A link on several fields is several records, one after another by id, that join the same two
tables the same way; `RptDatabase.Links` folds them into one `RptTableLink`.

`NativeJoin` joins the tables' rows in memory, as Crystal does for commands: starting from the
first table it follows the links outward, one table at a time, keeping the rows the join kind
says. Fields match as SQL compares them: a null matches nothing, text ignores trailing blanks
(CHAR padding), numbers compare by value. A link between two tables already joined narrows the
rows; tables no link reaches are joined as a cross product, every row with every row of the
others (in practice a one-row lookup such as the bank's business date). Only equality links are
joined; another comparison is refused with a data-source error.

The joined table names each column by its field. When two tables share a field name, the later
table's column is named `Alias.Field`, and a field object or formula that names that table
reads it.

## How Crystal fills in the placeholders

Command authors write numbers bare (`fetch first {?count} rows only`) and text either inside
quotes (`name = '{?customer}'`) or bare (`right(code,4)={?branchCode}`). A multi-value
parameter becomes a list: `in {?codes}`.

`RptCommandText.Bind` writes a value into the SQL by its type, the type the command declares
for the parameter:

- A **number** goes in as it is (a negative one in parentheses).
- **Text outside quotes** goes in as a quoted literal, its quotes doubled. A bare
  `right(code,4)={?branchCode}` with the string parameter `00001001` runs as
  `right(code,4)='00001001'`, a text comparison, as Crystal's server runs it. Written bare,
  Db2 turns every branch code into a number and fails on the first one with a letter
  (`SQL0420N Invalid character found in a character string argument of the function
  "DECFLOAT"`). Text holding a backslash or NUL, which some databases read as an escape, is
  passed as a parameter marker instead.
- **Text inside quotes** is passed as a parameter marker (digits stay in the literal).

| Command text | Value | SQL run | Bound |
| --- | --- | --- | --- |
| `fetch first {?n} rows only` | number `10` | `fetch first 10 rows only` | none |
| `x - {?n}` | number `-5` | `x - (-5)` | none |
| `right(code,4) = {?branch}` | text `00001001` | `right(code,4) = '00001001'` | none |
| `name = {?name}` | text `O'Brien` | `name = 'O''Brien'` | none |
| `name = '{?name}'` | text `O'Brien` | `name = ?` | `O'Brien` |
| `name like '%{?name}%'` | text `smi` | `name like '%' \|\| ? \|\| '%'` | `smi` |
| `code in {?codes}` | text `A`, `B` | `code in ('A', 'B')` | none |

Placeholders inside comments are left alone. The marker is `?` for ODBC, OLE DB and IBM's DB2
provider, `:p0`, `:p1`, ... for Oracle, and `@p0`, `@p1`, ... for the others.

## When the native engine queries

`NativeRptEngine` runs the commands when the viewer asks for fresh data (**Refresh**), when the
report saved no rows, or when the caller gives a command parameter a value other than the one
the rows were saved with. Otherwise it prints the saved rows, as Crystal does. A `DataSet`
passed with `SetDataSource` always wins.

A report that reads a **database table** rather than a command gets
`select "COL1", "COL2", ... from "SCHEMA"."TABLE"`: the columns the report knows, the names
quoted with the driver's *Quote Prefix* and *Quote Suffix* capabilities (`"` when absent).
Crystal adds the record selection formula as a WHERE clause; the native engine reads every row
and applies the formula afterwards, as it does to saved rows ([Formulas](07-formulas.md)).

The connection comes from `NativeRptEngineOptions.ConnectionFactory`. By default it is ODBC, to
the data source named like the report's database, with the user stored in the report, both
overridable with `RptViewerOptions.Connection`. Results keep the provider's column types and are
named by column, like the saved rows.

## The corpus

All 40 reports read from IBM DB2: 36 through Crystal's DB2 driver (`crdb_db2cli.dll`), 3 through
ODBC, and 1 older report with a `Database` stream instead of `QESession`. The 39 with a
`QESession` stream all use commands (one or two), with up to three parameters, typed 6, 9 or 11,
and none links its commands. Of the 144 reports of a banking corpus, three link theirs: two join two commands
on a branch code (left outer), one joins two tables. One more report, made later through Crystal's JDBC driver
(`crdb_jdbc.dll`, server `jdbc:db2://host:port/DB`), reads a single table. `rpt-inspect <file.rpt> --database` prints what this chapter describes.
