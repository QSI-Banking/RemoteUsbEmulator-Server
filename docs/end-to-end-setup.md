# QSI USB/IP: end-to-end setup

Last verified: 2 December 2026

## Overview

This guide takes two freshly installed Windows machines to a working remote USB device: the server shares a USB device, and a user on the client attaches it over mutual TLS with a one-time code from an authenticator app. Every screenshot and every command output below is from a real run on fresh evaluation installs of Windows; nothing was configured beforehand.

|  | Server | Client |
| --- | --- | --- |
| Windows | Windows Server 2022 (any Windows 10/11 or Server, x64) | Windows 10 IoT Enterprise LTSC 21H2, build 19044 (tested on Windows 10 Enterprise LTSC 2021, the same build) |
| Name and address in this guide | `QSI-SERVER`, 192.168.77.10 | `QSI-CLIENT`, 192.168.77.20 |
| Installs | SQL Server Express, `QSIUSBD_1.0.0_x64.msi` | `QSIUSB-0.9.8.2-x64-release.exe` |
| Signed in as | A local administrator (`Administrator`) | A local administrator (`qsiadmin`) |

What you need before you start:

- Both installers, built from the repositories (README, Building from source) or handed to you.
- A local administrator account on both machines, and internet access on the server for the SQL Server Express download.
- TCP port 3241 open from the client to the server.
- A phone with an authenticator app (Microsoft Authenticator, Google Authenticator or similar) for the user who will attach the device.
- A USB device plugged into the server. This guide shares a USB stick.

The order matters: the server first (parts 1 to 6), then the client (parts 7 to 9). Run every command in **Windows PowerShell opened with Run as administrator**; the window title then starts with "Administrator:".

## 1. Server: install SQL Server Express

The server keeps users, shared devices, allowed client certificates and the audit log in SQL Server; the free Express edition on the server itself is enough. Skip this part if your DBA gives you a database on an existing SQL Server.

1. Download the Express installer from Microsoft (search "SQL Server Express download"; this guide used `SQL2022-SSEI-Expr.exe`, which now installs SQL Server 2025 Express) and run it.
2. Choose **Basic**.

![SQL Server Express installer: Basic](/pid/qsiusbd/srv-sql-01.png)

3. Read the license terms and choose **Accept**.

![SQL Server Express license terms](/pid/qsiusbd/srv-sql-02.png)

4. Keep the install location and choose **Install**. The installer downloads about 730 MB and installs; it took about 6 minutes here.

![SQL Server Express install location](/pid/qsiusbd/srv-sql-03.png)

![SQL Server Express installing](/pid/qsiusbd/srv-sql-05.png)

5. When it says **Installation has completed successfully**, note the instance name, `SQLEXPRESS`, and choose **Close**. The instance is `.\SQLEXPRESS` from now on. The installer also installs `sqlcmd`, used in part 5.

![SQL Server Express installation completed](/pid/qsiusbd/srv-sql-06.png)

## 2. Server: certificates

Every connection is mutual TLS, so you need three certificates before installing:

| Certificate | Where it goes | Used for |
| --- | --- | --- |
| A CA that issues the client certificates | Server and client: Local Computer > Trusted Root | The server trusts client certificates from it; the client trusts the server certificate through it |
| Server certificate, with private key, Server Authentication, a DNS name | Server: Local Computer > Personal | The TLS server identity; the DNS name is what the client checks (here `qsi-server`) |
| One client certificate per client PC, with private key, Client Authentication | Client: Local Computer > Personal | The client PC's identity; the server allows it by thumbprint |

In production, request these from your company's PKI. For a test setup, create them on the server as below (the script from the server README).

1. Create the test CA and the server certificate:

```powershell
New-Item -ItemType Directory -Force C:\certs | Out-Null
$ca = New-SelfSignedCertificate -Subject 'CN=QSI USB Test CA' -KeyUsage CertSign, CRLSign -KeyExportPolicy Exportable -TextExtension @('2.5.29.19={critical}{text}ca=true') -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(2)
Export-Certificate -Cert $ca -FilePath C:\certs\qsi-test-ca.cer
Import-Certificate -FilePath C:\certs\qsi-test-ca.cer -CertStoreLocation Cert:\LocalMachine\Root
New-SelfSignedCertificate -Subject 'CN=qsi-server' -DnsName 'qsi-server' -Signer $ca -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.1') -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(1)
```

Output (shortened; PowerShell lists every property of each certificate):

```
    Directory: C:\certs

Mode                 LastWriteTime         Length Name
----                 -------------         ------ ----
-a----         12/2/2026   1:42 PM            803 qsi-test-ca.cer

Thumbprint               : 6433995CE19D56F146217B431C273FB4609FC313
Subject                  : CN=QSI USB Test CA
...
HasPrivateKey            : True
Thumbprint               : FD25F27F846888E1D7CAC3F427A89D68E612B541
Issuer                   : CN=QSI USB Test CA
Subject                  : CN=qsi-server
EnhancedKeyUsageList     : {Server Authentication (1.3.6.1.5.5.7.3.1)}
DnsNameList              : {qsi-server}
```

2. Create the client certificate, export it with its private key for the client PC, and remove it from the server. PowerShell asks for a password for the `.pfx`; keep it for part 7.

```powershell
$client = New-SelfSignedCertificate -Subject 'CN=qsi-client, O=QSI' -Signer $ca -KeyExportPolicy Exportable -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.2') -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(1)
$password = Read-Host -AsSecureString 'Password for the client .pfx'
Export-PfxCertificate -Cert $client -FilePath C:\certs\qsi-client.pfx -Password $password
Export-Certificate -Cert $client -FilePath C:\certs\qsi-client.cer
Remove-Item "Cert:\LocalMachine\My\$($client.Thumbprint)"
$client.Thumbprint
```

Output:

```
Password for the client .pfx: **************

    Directory: C:\certs

Mode                 LastWriteTime         Length Name
----                 -------------         ------ ----
-a----         12/2/2026   1:43 PM           3525 qsi-client.pfx
-a----         12/2/2026   1:43 PM            818 qsi-client.cer
608D35EEF30A1BB4BF167FBFCCA283EF8AD0B8B2
```

![Certificates created in PowerShell](/pid/qsiusbd/srv-cert-02.png)

You now have, in `C:\certs`: `qsi-test-ca.cer` and `qsi-client.pfx` for the client PC, and `qsi-client.cer` for part 6. Copy the first two to the client PC (a USB stick or a file share).

## 3. Server: the administrators group

Only members of one Windows group may change the server's settings (share devices, add users, allow client PCs). Every such change asks for a member's user name and password, and is written to the audit log under that name. Members do not need to be Windows administrators.

On a domain, the network administrator creates the group (for example `CORP\QSI USB Operators`) and adds the people; skip to part 4. On a stand-alone server, create a local group and a member:

```powershell
New-LocalGroup -Name 'QSI USB Operators' -Description 'May change the QSI USB Device Host settings'
$operatorPassword = Read-Host -AsSecureString 'Password for qsi-operator'
New-LocalUser -Name 'qsi-operator' -FullName 'QSI USB operator' -Password $operatorPassword -PasswordNeverExpires
Add-LocalGroupMember -Group 'Users' -Member 'qsi-operator'
Add-LocalGroupMember -Group 'QSI USB Operators' -Member 'qsi-operator'
Get-LocalGroupMember -Group 'QSI USB Operators'
```

Output:

```
Name              Description
----              -----------
QSI USB Operators May change the QSI USB Device Host settings

Password for qsi-operator: ****************

Name         Enabled Description
----         ------- -----------
qsi-operator True

Name            : QSI-SERVER\qsi-operator
SID             : S-1-5-21-742056079-2334032326-2191713109-1003
PrincipalSource : Local
ObjectClass     : User
```

![Operators group and member created](/pid/qsiusbd/srv-group-02.png)

- The password must meet the Windows complexity rules and must not contain the account's name or parts of its full name. Here `New-LocalUser` first refused a password containing "Operator" ("does not meet the length, complexity, or history requirements").
- Members sign in with an interactive logon, so they need "Allow log on locally" on the server. Members of `Users` have it by default.

## 4. Server: install QSIUSBD

Run `QSIUSBD_1.0.0_x64.msi` as an administrator (double-click it and accept the User Account Control prompt).

1. **Install QSIUSBD**: choose **Next**.

![QSIUSBD setup: welcome](/pid/qsiusbd/srv-msi-01.png)

2. **Connection settings**: keep TLS port `3241` and the session limit `10` minutes unless you need otherwise. Open **Server certificate** and pick the server certificate from part 2 (`qsi-server`); the list shows every certificate in Local Computer > Personal that has a private key.

![QSIUSBD setup: choosing the server certificate](/pid/qsiusbd/srv-msi-03.png)

3. Open **CA that issues client certificates** and pick the CA (`QSI USB Test CA`). The list shows every certificate in Trusted Root and Intermediate, so check the name.

![QSIUSBD setup: choosing the client CA](/pid/qsiusbd/srv-msi-04.png)

4. Check both choices and choose **Next**.

![QSIUSBD setup: connection settings filled in](/pid/qsiusbd/srv-msi-05.png)

5. **Database**: enter the SQL Server instance (`.\SQLEXPRESS`), keep the database name `usbipd`, and enter the administrators group from part 3 as `COMPUTER\group` or `DOMAIN\group` (here `QSI-SERVER\QSI USB Operators`). With SQL Server Express on the server itself, tick **Trust the SQL Server certificate**: Express uses a self-signed certificate and the connection fails without it. Leave it unticked for a SQL Server with a trusted certificate. Choose **Install**.

![QSIUSBD setup: database page filled in](/pid/qsiusbd/srv-msi-07.png)

![QSIUSBD setup: installing](/pid/qsiusbd/srv-msi-08.png)

6. **Completed**: choose **Close**.

![QSIUSBD setup: completed](/pid/qsiusbd/srv-msi-09.png)

The installer adds the `qsiusbd` service (QSI USB Device Host), the VirtualBox USB drivers it uses, a firewall rule for the TLS port and `qsiusbd` on the PATH. **Open a new PowerShell window** (as administrator) so it finds `qsiusbd`, and check the service:

```powershell
Get-Service qsiusbd, VBoxUsbMon
Get-WinEvent -LogName qsiusbd/Operational -MaxEvents 5 | Format-Table TimeCreated, Id, LevelDisplayName, Message -Wrap
```

Output:

```
Status   Name               DisplayName
------   ----               -----------
Running  qsiusbd            QSI USB Device Host
Running  VBoxUsbMon         VirtualBox USB Monitor Service

TimeCreated          Id LevelDisplayName Message
-----------          -- ---------------- -------
12/2/2026 1:49:35 PM 27 Warning          Shared devices cannot be watched or updated in the
                                         database: An exception has been raised that is likely due
                                         to a transient failure. Consider enabling transient error
                                         resiliency by adding 'EnableRetryOnFailure' to the
                                         'UseSqlServer' call.
```

The warning every few seconds is expected until part 5: the database does not exist yet.

Silent install, with the same choices (thumbprints from part 2):

```powershell
msiexec /i QSIUSBD_1.0.0_x64.msi /qn TLS_PORT=3241 SESSION_MAX_MINUTES=10 TLS_SERVER_CERT=FD25F27F846888E1D7CAC3F427A89D68E612B541 TLS_CLIENT_CA=6433995CE19D56F146217B431C273FB4609FC313 SQL_SERVER=.\SQLEXPRESS SQL_DATABASE=usbipd SQL_TRUST_SERVER_CERT=1 ADMIN_GROUP="QSI-SERVER\QSI USB Operators"
```

## 5. Server: create the database

Three steps: let the administrators group create the database, create it with `qsiusbd db migrate` signed in as a member, then give the service and the group their roles. Run the `sqlcmd` lines as the Windows administrator who installed SQL Server Express (a SQL Server sysadmin); on a shared SQL Server, a DBA runs them.

1. Give the group a SQL Server login that may create databases:

```powershell
sqlcmd -S .\SQLEXPRESS -E -C -Q "CREATE LOGIN [QSI-SERVER\QSI USB Operators] FROM WINDOWS; ALTER SERVER ROLE dbcreator ADD MEMBER [QSI-SERVER\QSI USB Operators];"
sqlcmd -S .\SQLEXPRESS -E -C -Q "SELECT name, type_desc FROM sys.server_principals WHERE name LIKE '%QSI%'"
```

Output:

```
name                          type_desc
----------------------------- ------------------------------
QSI-SERVER\Administrator       WINDOWS_LOGIN
QSI-SERVER\QSI USB Operators   WINDOWS_GROUP

(2 rows affected)
```

`-E` signs in with Windows authentication; `-C` trusts the Express instance's self-signed certificate.

2. Create the database and its schema:

```powershell
qsiusbd db migrate
```

A **Windows Security** dialog asks for the credentials of a member of the administrators group. Enter the member's user name (`qsi-operator`) and password, and choose **OK**. Every change in part 6 shows the same dialog.

![Sign-in dialog for a member of the administrators group](/pid/qsiusbd/srv-migrate-03.png)

![Sign-in dialog filled in](/pid/qsiusbd/srv-migrate-04.png)

Output:

```
qsiusbd: info: Applied migration 20261112201210_Initial.
qsiusbd: info: Applied migration 20261112220115_BindsAndAttachments.
qsiusbd: info: Applied migration 20261112225642_ClientCertificates.
qsiusbd: info: Applied migration 20261113203019_OtpSecrets.
qsiusbd: info: Applied migration 20261114055930_WatchedBinds.
qsiusbd: info: Applied migration 20261114071718_RemovePolicyRules.
qsiusbd: info: Applied migration 20261114080648_EncryptOtpSecrets.
qsiusbd: info: Applied migration 20261116185802_AddBindArrival.
qsiusbd: info: The roles usbipd_service and usbipd_admin are up to date; add the service account and
 the administrators to them.
```

3. Give the service (it runs as `NT AUTHORITY\SYSTEM`) and the group their roles, take the database-creation right back, and restart the service:

```powershell
sqlcmd -S .\SQLEXPRESS -E -C -d usbipd -Q "CREATE USER [NT AUTHORITY\SYSTEM] FOR LOGIN [NT AUTHORITY\SYSTEM]; ALTER ROLE usbipd_service ADD MEMBER [NT AUTHORITY\SYSTEM]; CREATE USER [QSI-SERVER\QSI USB Operators] FOR LOGIN [QSI-SERVER\QSI USB Operators]; ALTER ROLE usbipd_admin ADD MEMBER [QSI-SERVER\QSI USB Operators];"
sqlcmd -S .\SQLEXPRESS -E -C -Q "ALTER SERVER ROLE dbcreator DROP MEMBER [QSI-SERVER\QSI USB Operators];"
Restart-Service qsiusbd
Get-WinEvent -LogName qsiusbd/Operational -MaxEvents 1 | Format-List TimeCreated, Id, Message
```

The `sqlcmd` lines print nothing when they succeed. The newest log entry shows the service listening:

```
TimeCreated : 12/2/2026 1:54:16 PM
Id          : 14
Message     : Listening for TLS connections on [::]:3241 with server certificate 'CN=qsi-server' (FD25F27F846888E1D7CAC3F427A89D68E612B541), valid until 12/02/2027 13:42:49.
```

For a remote SQL Server, use the server's computer account (`DOMAIN\SERVER$`) instead of `NT AUTHORITY\SYSTEM`.

## 6. Server: allow the client, share a device, add a user

Each command below that changes something shows the Windows Security dialog from part 5; sign in as a member of the administrators group each time. (To sign in once for several commands, run `qsiusbd admin` and type the commands at its prompt.)

1. Allow the client PC's certificate (`qsi-client.cer` from part 2), and check:

```powershell
qsiusbd client add --certificate C:\certs\qsi-client.cer --name QSI-CLIENT
qsiusbd client list
```

```
qsiusbd: info: Client certificate 608D35EEF30A1BB4BF167FBFCCA283EF8AD0B8B2 ('QSI-CLIENT') may connect to all servers.
Client certificates:
THUMBPRINT                                STATE     EXPIRES     NAME
608D35EEF30A1BB4BF167FBFCCA283EF8AD0B8B2  Enabled   2027-12-02  QSI-CLIENT
```

2. Find the device to share:

```powershell
qsiusbd list
```

```
Connected:
BUSID  VID:PID    DEVICE                                                        STATE
1-2    46f4:0001  USB Mass Storage Device                                       Not shared
1-5    0627:0001  USB Input Device                                              Not shared

Persisted:
GUID                                  DEVICE
```

3. Share it by its BUSID. Windows stops using the device on the server from now on.

```powershell
qsiusbd bind --busid 1-2
```

![Sign-in dialog for qsiusbd bind](/pid/qsiusbd/srv-bind-dialog.png)

```
qsiusbd: info: Device with busid '1-2' is shared: QEMU USB HARDDRIVE.
  VID:PID:      46f4:0001
  Serial:       QSILAB0001
  Port:         PCIROOT(0)#PCI(0200)#USBROOT(0)#USB(2)
  Plugged in:   2026-12-02 13:56:43
  Interfaces:   08 Mass storage
  Fingerprint:  F1EAC8412C88024992E87B24C473EC519598F2656E3CEBF904AA6937AFFE735A
```

4. Add the user who will attach it, mapped to that device. The command shows a QR code and the secret as text, once:

```powershell
qsiusbd user add --name alice --busid 1-2
```

![QR code and secret for the new user](/pid/qsiusbd/srv-user-add-01.png)

Scan the QR code with the user's authenticator app (or type the secret into it), then press **Enter**; the secret is removed from the screen and is never shown again. Do this with the user present: anyone who sees the secret can generate their codes. If the phone is lost later, run `qsiusbd user otp reset --name alice`.

```
qsiusbd: info: User 'alice' mapped to 'QEMU USB HARDDRIVE' (USB\VID_46F4&PID_0001\QSILAB0001).
qsiusbd: info: The secret for 'alice' was shown and removed from the screen.
```

5. Check:

```powershell
qsiusbd user list
qsiusbd list
```

```
Users:
USER                      OTP      BUSID  STATE                   DEVICE
alice                     Set      1-2    Shared                  QEMU USB HARDDRIVE
Connected:
BUSID  VID:PID    DEVICE                                                        STATE
1-2    46f4:0001  QEMU USB HARDDRIVE                                            Shared
1-5    0627:0001  USB Input Device                                              Not shared
```

![qsiusbd user list and list after adding the user](/pid/qsiusbd/srv-user-add-02.png)

The server is ready. After every restart of the service or the server, run `qsiusbd bind --review` (after a server restart every device needs `qsiusbd unbind` and `qsiusbd bind` again: a device could have been swapped while the server was off).

## 7. Client: test signing, certificates, network

1. **Test signing.** The client drivers are test-signed for now, so Windows loads them only with Secure Boot off (in the PC's firmware settings) and test signing on. Turn test signing on and restart:

```powershell
bcdedit /set testsigning on
Restart-Computer
```

```
The operation completed successfully.
```

After the restart, the desktop shows **Test Mode** in the bottom right corner.

![Client desktop showing Test Mode](/pid/qsiusbd/cli-testsign-02.png)

If `bcdedit` says the value is protected by Secure Boot policy, turn Secure Boot off in the firmware first. `Confirm-SecureBootUEFI` shows whether it is on (`True`); on a PC that boots without UEFI it reports "Cmdlet not supported on this platform", which also means no Secure Boot.

2. **Certificates.** Copy `qsi-test-ca.cer` and `qsi-client.pfx` from part 2 to `C:\certs` on the client, then import them into the Local Computer stores (PowerShell asks for the `.pfx` password):

```powershell
Import-Certificate -FilePath C:\certs\qsi-test-ca.cer -CertStoreLocation Cert:\LocalMachine\Root
Import-PfxCertificate -FilePath C:\certs\qsi-client.pfx -CertStoreLocation Cert:\LocalMachine\My -Password (Read-Host -AsSecureString 'Password for qsi-client.pfx')
```

```
   PSParentPath: Microsoft.PowerShell.Security\Certificate::LocalMachine\Root

Thumbprint                                Subject
----------                                -------
6433995CE19D56F146217B431C273FB4609FC313  CN=QSI USB Test CA

   PSParentPath: Microsoft.PowerShell.Security\Certificate::LocalMachine\My

Thumbprint                                Subject
----------                                -------
608D35EEF30A1BB4BF167FBFCCA283EF8AD0B8B2  CN=qsi-client, O=QSI
```

![Client certificates imported](/pid/qsiusbd/cli-certs-01.png)

Once imported, delete the `.pfx` from `C:\certs`: it holds the PC's private key.

3. **Network.** Check that the client reaches the server's TLS port:

```powershell
Test-NetConnection 192.168.77.10 -Port 3241
```

```
ComputerName     : 192.168.77.10
RemoteAddress    : 192.168.77.10
RemotePort       : 3241
InterfaceAlias   : Ethernet 2
SourceAddress    : 192.168.77.20
TcpTestSucceeded : True
```

`TcpTestSucceeded : False` means a firewall or routing problem between the two; the installer already opened the port in the server's Windows Firewall. A successful check shows up in the server log as a failed TLS handshake ("Received an unexpected EOF"), because the test closes the connection right away; that is harmless.

## 8. Client: install QSIUSB

Run `QSIUSB-0.9.8.2-x64-release.exe` as an administrator (double-click it and accept the User Account Control prompt). The installer does not use PowerShell.

1. **Welcome**: choose **Next**.

![QSIUSB setup: welcome](/pid/qsiusbd/cli-setup-01.png)

2. **License Agreement**: read it, keep **I accept the agreement**, choose **Next**.

![QSIUSB setup: license agreement](/pid/qsiusbd/cli-setup-02.png)

3. **Select Destination Location**: keep `C:\Program Files\QSIUSB`, choose **Next**.

![QSIUSB setup: destination](/pid/qsiusbd/cli-setup-03.png)

4. **Select Components**: keep **Full installation**. Main Files and Client are required; GUI, the SDK and the debug files are optional. Choose **Next**.

![QSIUSB setup: components](/pid/qsiusbd/cli-setup-04.png)

5. **USB/IP server**: enter the server's address (`192.168.77.10`, or its host name) and the server certificate name, which must match the DNS name in the server certificate (`qsi-server`). Keep port `3241`. The SHA-256 pin is optional: with it, only that exact server certificate is accepted. Choose **Next**.

![QSIUSB setup: server settings filled in](/pid/qsiusbd/cli-setup-06.png)

6. **Client certificate**: pick this PC's certificate from part 7 (`qsi-client`, issued by `QSI USB Test CA`) and choose **Next**. The list shows the certificates in Local Computer > Personal that have a private key.

![QSIUSB setup: client certificate](/pid/qsiusbd/cli-setup-07.png)

7. **Select Start Menu Folder** and **Select Additional Tasks**: keep the defaults (the Visual C++ Redistributable is needed), choose **Next** on each.

![QSIUSB setup: Start Menu folder](/pid/qsiusbd/cli-setup-08.png)

![QSIUSB setup: additional tasks](/pid/qsiusbd/cli-setup-09.png)

8. **Ready to Install**: choose **Install**.

![QSIUSB setup: ready to install](/pid/qsiusbd/cli-setup-10.png)

9. Windows asks twice whether to install driver software it cannot verify, once for each driver (the drivers are test-signed). Choose **Install this driver software anyway** both times.

![Windows Security: driver publisher cannot be verified](/pid/qsiusbd/cli-setup-11-6.png)

10. **Completing the QSIUSB Setup Wizard**: keep **Yes, restart the computer now** and choose **Finish**. Windows restarts.

![QSIUSB setup: completing, restart](/pid/qsiusbd/cli-setup-13-5.png)

Silent install, with the same choices (`/CLIENTCERT` is the client certificate's thumbprint):

```powershell
QSIUSB-0.9.8.2-x64-release.exe /VERYSILENT /SERVER=192.168.77.10 /PORT=3241 /SERVERNAME=qsi-server /CLIENTCERT=608D35EEF30A1BB4BF167FBFCCA283EF8AD0B8B2
```

A silent install still stops at the driver prompts in step 9 unless the test-signing certificate is already in Local Computer > Trusted Publishers.

## 9. Client: attach, check, detach

The user attaches the device with their user name and the current 6-digit code from their authenticator app. This needs no administrator rights.

1. Attach. The client asks for the code:

```powershell
qsiusb attach --user alice
```

![qsiusb attach asking for the one-time password](/pid/qsiusbd/cli-attach-01.png)

```
One-time password:
successfully attached busid '1-2' for user 'alice' to port 31
```

2. Check what is attached:

```powershell
qsiusb port
```

```
Imported USB devices
====================
Port 31: device in use at Super Speed(5000Mbps)
         QEMU : unknown product (46f4:0001)
           -> usbip://192.168.77.10:3241/1-2
           -> remote bus/dev: 001/002
           -> serial:
           -> mode: low-latency
```

The device now works as if it were plugged into the client; this USB stick appears in Explorer as drive D:.

![The shared USB stick in Explorer on the client](/pid/qsiusbd/cli-explorer.png)

On the server, `qsiusbd list` shows it as attached, and the log records who took it:

```
BUSID  VID:PID    DEVICE                                                        STATE
1-2    46f4:0001  QEMU USB HARDDRIVE                                            Attached

Client 192.168.77.20 connected with certificate 'CN=qsi-client, O=QSI' (608D35EEF30A1BB4BF167FBFCCA283EF8AD0B8B2).
Client 192.168.77.20 authenticated as user 'alice'; device at 1-2.
Client 192.168.77.20 claimed device at 1-2 (USB\VID_46F4&PID_0001\QSILAB0001).
```

3. Detach when done (or `qsiusb detach --all`). The session also ends by itself at the server's session limit (10 minutes here); the client never reconnects on its own, so the next attach needs a new code.

```powershell
qsiusb detach --port 31
```

```
port 31 is successfully detached
```

On the server the device is `Shared` again, and the log says `Client 192.168.77.20 released device at 1-2`.

**If the attach is refused** with "Your device cannot be attached until an administrator checks it on the server", the qsiusbd service has restarted since the device was shared. On the server, run `qsiusbd bind --review`, sign in, check the device's details and answer `y`:

![qsiusbd bind --review asking to share the device again](/pid/qsiusbd/srv-review-01.png)

```
qsiusbd: info: Confirmed: QEMU USB HARDDRIVE.
qsiusbd: info: Review: 1 confirmed, 0 refused, 0 left for later.
```

**If the client PC stops responding and restarts with a blue screen during the attach**, it has a client build from before 2 Dec 2026: kernel TLS used a security package that unpatched Windows 10 19044 cannot hand to the kernel. Install a current client build. The server log then shows the client connecting but "did not sign in within 10 seconds".

## 10. Troubleshooting

The server log explains every refusal: Event Viewer > Applications and Services Logs > qsiusbd > Operational, or:

```powershell
Get-WinEvent -LogName qsiusbd/Operational -MaxEvents 30 | Format-Table TimeCreated, Id, LevelDisplayName, Message -Wrap
```

| What you see | Cause | Fix |
| --- | --- | --- |
| `qsiusbd : The term 'qsiusbd' is not recognized` right after installing | The window was opened before the installer added `qsiusbd` to the PATH | Open a new PowerShell window |
| Log: "Shared devices cannot be watched or updated in the database" every few seconds | The database does not exist yet, or the service has no SQL access | Part 5 |
| `New-LocalUser`: "does not meet the length, complexity, or history requirements" | The password contains the account name or part of its full name, or is too simple | Choose another password |
| After signing in: "... is not a member of ..." | The account signed in is not in the administrators group | Sign in as a member; check `Get-LocalGroupMember` |
| Log: "TLS handshake with client ... failed: Received an unexpected EOF" | A port check such as `Test-NetConnection`, or a client whose certificate is not trusted | Harmless after a port check; otherwise check the client's certificates (part 7) and `qsiusbd client list` |
| Log: "did not sign in within 10 seconds after the TLS handshake" | The client connected but sent no user name and code in time | See the note in part 9 |
| Client: "Authentication failed" | Unknown user, wrong code, or a code already used | Wait for the next code; check the phone's clock. Three wrong codes in a minute unshare the device until an administrator runs `qsiusbd bind` again |
| Client: "Cannot be attached until an administrator checks it" | The service restarted, or the device was unplugged | On the server: `qsiusbd list`, then `qsiusbd bind --review` or `qsiusbd bind` |
| Driver prompt "Windows can't verify the publisher of this driver software" | The client drivers are test-signed | Part 8, step 9 |

The server README (Configuration reference) lists every setting in `appsettings.json` next to `qsiusbd.exe`; change one there and restart the service.
