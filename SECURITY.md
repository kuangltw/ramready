# Security

Please report security problems by opening an [issue](https://github.com/kuangltw/ramready/issues). Issues are public, so leave out passwords and other private data. Only the latest release is supported.

`ramready` runs with your own rights, and asks other processes only for the rights to query them and set their quota (`PROCESS_QUERY_LIMITED_INFORMATION`, `PROCESS_SET_QUOTA`). It opens no network connections and writes only to `%LOCALAPPDATA%\ramready` and to files you name with `--out`.
