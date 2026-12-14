# NexaLink Mobile ProGuard / R8 keep rules for Release builds
-keep class org.webrtc.** { *; }
-dontwarn org.webrtc.**

-keep class com.google.mlkit.** { *; }
-dontwarn com.google.mlkit.**

-keep class com.nexalink.mobile.protocol.** { *; }
