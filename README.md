# Zypher

An end-to-end encrypted chat app: a **.NET MAUI** app, a **C# console server** that talks to the apps over plain TCP sockets (wrapped in TLS), and a **MariaDB / MySQL** database.

| Project | What it is |
|---|---|
| `Zypher` | The app (Windows; Android also builds) |
| `ZypherServer` | The chat server (console, port **5000**) |
| `ZypherTrainer` | A console program that trains the AI document-photo model (only needed to retrain it) |

---

## 1. What you need

- **Windows 10/11**
- **Visual Studio 2022 (17.12+) or newer**, with the workloads **.NET Multi-platform App UI development** and **.NET desktop development**, and the **.NET 9 SDK**
- **XAMPP** (for MariaDB + phpMyAdmin) – or any MySQL / MariaDB server on `localhost:3306`
- Internet the first time (NuGet packages)

## 2. Set up the database (once)

1. Open the **XAMPP Control Panel** and **Start** both **Apache** and **MySQL**.
2. Open `http://localhost/phpmyadmin` → **SQL** tab, and create a user that can only use the Zypher database (choose your own password):
   ```sql
   CREATE USER 'zypher'@'localhost' IDENTIFIED BY 'choose-a-password';
   GRANT ALL PRIVILEGES ON zypher.* TO 'zypher'@'localhost';
   FLUSH PRIVILEGES;
   ```
3. Check it: `SHOW GRANTS FOR 'zypher'@'localhost';` must show **two** lines, the second one `GRANT ALL PRIVILEGES ON zypher.*`.
   If only `GRANT USAGE` appears: **User accounts** → `zypher` → **Edit privileges** → **Database** → choose `zypher` → **Go** → **Check all** → **Go**.

You don't create the database or the tables yourself: the server creates the `zypher` database and all its tables the first time it runs.

## 3. Create `secrets.txt` (once)

The real passwords and keys are **never** in the code or on GitHub. The server reads them from `ZypherServer\secrets.txt` (it is in `.gitignore`).

1. Copy `ZypherServer\secrets.example.txt` to `ZypherServer\secrets.txt`.
2. Fill in the values:

| Line | What it is | If it is empty |
|---|---|---|
| `DbUser`, `DbPassword` | The database user from step 2 | The server stops with a message |
| `CertPassword` | Any long password you choose – it locks `server.pfx` | The server stops with a message |
| `CodeSecret` | At least 16 random characters – the key for the email codes' HMAC | The server stops with a message |
| `SmtpUser`, `SmtpPass`, `FromAddress` | A Gmail address and its **App password** (Google account → Security → App passwords) – sends the sign-up and password-reset codes | No emails: sign-up / reset answer with an error (the codes are never printed in the console) |
| `GiphyApiKey` | A free key from developers.giphy.com | GIF search is off |
| `GoogleClientId`, `GoogleClientSecret` | A Google OAuth client (type **Desktop app**) – the button is shown on Windows only | "Sign in with Google" is off |

The first time the server runs it also creates `server.pfx` (its TLS certificate and private key, locked with `CertPassword`) next to `secrets.txt`. **Never commit `secrets.txt` or `server.pfx`** (both are in `.gitignore`).

## 4. Run

1. Open `Zypher.slnx` in Visual Studio.
2. Right-click the solution → **Configure Startup Projects** → **Multiple startup projects**:
   - `ZypherServer` → **Start**
   - `Zypher` → **Start**
   - `ZypherTrainer` → **None**
3. Build (**Ctrl+Shift+B**) and press **F5**.
4. In the server console check:
   - `[SERVER] Loaded secrets.txt`
   - `[DB] Connecting as zypher` – with **no** "Access denied" lines
   - `[TLS] Certificate fingerprint: ...`
   - `[SERVER] Zypher server started on port 5000`
5. In the app: **Sign up** (a code is emailed), or log in.
6. **The first connection** to a server shows its certificate fingerprint. Compare it with the `[TLS] Certificate fingerprint` line in the server console and press **Trust** only if they are the same.

**Two users on one computer:** right-click the `Zypher` project → **Debug → Start New Instance** to open a second window, and log in with another user.

## 5. The server address

The login page shows **"Server: 127.0.0.1 · Change"**.

| Where the app runs | Server address |
|---|---|
| The same computer as the server | `127.0.0.1` (the default) |
| Android emulator | `10.0.2.2` |
| Another computer / a phone on the same Wi-Fi | The server computer's IPv4 address (run `ipconfig`) |

For other devices: allow `ZypherServer` in **Windows Firewall** when Windows asks (port 5000), and keep both devices on the same network. The address is saved on the device.

**LAN mode:** if the server goes down, apps on the same network keep chatting directly (ports 5050–5059), and the messages are uploaded when the server is back. Allow Zypher in the firewall for this too.

## 6. The AI: document-photo detection

When a photo is about to be sent, a model **on the device** checks if it is a picture of a document. If it is, **View once** is turned on and a note explains why (the user can turn it off). The photo is checked before it is encrypted and is never sent anywhere for this.

- `Zypher\Resources\Raw\mobilenetv2-12.onnx` – MobileNetV2, a ready-made image model (ONNX Model Zoo). It turns a photo into 1000 numbers.
- `Zypher\Resources\Raw\document-classifier.json` – our own logistic-regression model, trained by `ZypherTrainer`. It turns those numbers into a score from 0 to 1.
- `Zypher\PhotoClassifier.cs` runs both with **ONNX Runtime**.

**Retraining** (only if you want to improve the model):
1. Put pictures in `C:\Users\<you>\ZypherAI\data\document\` and `...\data\photo\` (JPG/PNG; made-up documents only – no real IDs or personal details). Put `mobilenetv2-12.onnx` in `C:\Users\<you>\ZypherAI\`.
2. Right-click `ZypherTrainer` → **Debug → Start New Instance**. It prints the confusion matrix, precision and recall on test pictures it never trained on, and saves `document-classifier.json`.
3. Copy the new `document-classifier.json` into `Zypher\Resources\Raw\` and rebuild the app.

## 7. Common problems

| What you see | What to do |
|---|---|
| `Access denied for user 'zypher'@'localhost' to database 'zypher'` | The user has no permission on the database – step 2.3 |
| `Access denied ... (using password: YES)` | `DbPassword` in `secrets.txt` is not the user's password |
| The app says the server isn't running | Check that the server console is open and that the address on the login page is right |
| "The server's certificate changed" | Trust the new one only if you created a new `server.pfx` yourself |
| "Too many wrong tries" | After 5 wrong passwords from one device's IP address, that username is locked **from that IP** for 10 minutes (30 wrong tries from all addresses lock it everywhere). The tries are saved in the `rate_attempts` table, so **restarting the server does not clear them** – wait 10 minutes |
| No emails arrive | Check `SmtpUser` / `SmtpPass` (it must be a Gmail **App password**) and the spam folder |
| `[AI] Could not load the models` in the Debug output | The two files are missing from `Zypher\Resources\Raw\` – copy them and rebuild |
