# NexaLink Troubleshooting

- **Hotspot not detected on Windows:** Ensure your Windows laptop is connected to your Android phone's Personal Hotspot (not a VPN, Ethernet, or virtual adapter). Run `ConnectivityPoc` to inspect detected Wi-Fi interfaces.
- **Hotspot TCP probe fails (OEM AP Isolation):** Some Android manufacturers block client-to-host local traffic on mobile hotspots. Check your phone's hotspot settings for "AP Isolation" / "Isolate clients" and disable it if present. NexaLink will never silently fall back to mobile data/internet.
- **Bluetooth authorization failed:** Ensure Bluetooth is enabled on both Windows and Android, and that NexaLink Mobile is open in the foreground (Android restricts background BLE advertising/GATT).
- **Session terminated immediately:** Check if Windows was locked (`Win+L`), if the Wi-Fi hotspot IP changed, or if Bluetooth went out of range (>10s lease expiry).
- **Emergency Disconnect:** Press `Ctrl + Alt + F12` on Windows or click **Disconnect Now** to immediately terminate the session and release all held keys/mouse buttons.
