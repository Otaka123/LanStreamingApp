# تحليل مشروع LanScreenStreaming

تحليل لكيفية عمل المشروع: التشفير، الإرسال، الاستقبال، ونقاط التحسين المقترحة.

---

## 1. نظرة عامة على البنية

المشروع عبارة عن تطبيق بث شاشة عبر الشبكة المحلية (LAN) مبني بـ .NET (WPF):

| المكوّن | الدور |
|---|---|
| `LanScreenStreaming.App` | واجهة المستخدم (WPF): نافذة البث والمشاهدة |
| `LanScreenStreaming.Core` | كل منطق الشبكة والبروتوكول والتشفير/الترميز |
| `LanScreenStreaming.Tests` | اختبارات الوحدة |

داخل `Core` توجد المجلدات الرئيسية:

- **`Protocol/`** — البروتوكول الثنائي المخصص (حزم، تسلسل، CRC32)
- **`Server/`** — `StreamServer`: يستقبل اتصالات المشاهدين ويبث لهم
- **`Client/`** — `StreamClient`: يتصل بالمذيّع ويستقبل البث
- **`Session/`** — `ClientSession` + `SessionManager`: إدارة كل اتصال
- **`Media/`** — طبقة نقل الفيديو: TCP قديم أو RTP/UDP جديد
- **`Encoding/`** — `MediaFoundationEncoder` (H.264 عبر Media Foundation) + `YuvConverter`
- **`Decoding/`** — `MediaFoundationDecoder`
- **`Capture/`** — `WgcCapturer` (التقاط الشاشة عبر Windows Graphics Capture)

---

## 2. التشفير والأمان — الحقيقة الكاملة

### ⚠️ لا يوجد تشفير فعلي في المشروع

بعد مراجعة الكود بالكامل، **لا يوجد أي تشفير للبيانات**:

- لا يوجد `Aes` / `Encrypt` / `Xor` / TLS / `SslStream` في أي مكان.
- الـ "CRC32" الموجود هو **فحص سلامة (integrity check) فقط** وليس تشفيراً — أي شخص يستطيع قراءته وتعديله (CRC ضعيف ضد التلاعب المتعمد).
- الـ **PIN يُرسل كنص JSON صريح** داخل حزمة `AuthResponse` عبر TCP بدون أي حماية:

```@d:\VMax - Copy (4)\LanScreenStreaming.Core\Protocol\AuthPackets.cs:28-41
public class AuthResponsePacket
{
    [JsonPropertyName("pin")]
    public string Pin { get; set; } = string.Empty;
```

- فيديو H.264 يُرسل خاماً (Annex-B) بدون تشفير — أي شخص على الشبكة يستطيع التقاطه وعرضه.
- `AuthRequestPacket.Challenge` و `AuthResponsePacket.ChallengeResponse` موجودان في التعريف لكن **لا يُستخدمان فعلياً** — السيرفر يرسل `AuthRequest` بدون challenge (`PinRequired = true` فقط) والمقارنة تتم مباشرة `authResponse.Pin != _pin` في `StreamServer.cs:275`.

### ما يوجد فعلاً من "حماية"

1. **CRC32** على كل حزمة للتحقق من التلف (`PacketSerializer.cs`).
2. **Rate limiting**: 5 محاولات اتصال/دقيقة لكل IP، ثم حظر مؤقت 5 دقائق (`SessionManager.CheckRateLimit`).
3. **حد أقصى للمشاهدين** (افتراضي 5، حتى 20) + قائمة حظر IP يدوية.
4. **PIN اختياري** — إذا كان فارغاً لا يوجد أي تحقق هوية إطلاقاً.
5. مقارنة PIN **نصية مباشرة** — عرضة لتوقيت الهجوم نظرياً (عملياً غير مهم على LAN).

---

## 3. البروتوكول الثنائي المخصص

### ترويسة الحزمة (24 بايت) — `Packet.cs`

```
Offset  Size  Field
0       2     Magic = 0x4C53 ("LS")
2       1     Version = 0x01
3       1     Type (PacketType)
4       4     Sequence (uint32)
8       8     Timestamp (int64 ticks)
16      4     PayloadLength (uint32)
20      4     CRC32 (uint32)
24      ...   Payload
```

### أنواع الحزم (`PacketType`)

| النوع | الاتجاه | الغرض |
|---|---|---|
| `Hello` / `HelloAck` | C→S / S→C | مصافحة أولية + إصدار + hostname |
| `AuthRequest` / `AuthResponse` / `AuthSuccess` / `AuthFailure` | مصادقة PIN |
| `StreamConfig` | S→C | أبعاد، fps، bitrate، codec، ووسائط النقل |
| `VideoFrame` | S→C | إطار فيديو (مسار TCP فقط) |
| `Ping` / `Pong` | heartbeat (معطّل حالياً) |
| `Stats`, `Bye` | إحصائيات / قطع اتصال |
| `MediaReady` | C→S | المشاهد يعلن منفذ UDP الخاص به |
| `KeyframeRequest` | C→S | طلب IDR بعد فقدان بيانات |

### تسلسل الحمولة

- **الحزم التحكمية** (Hello, Auth, Config...): الـ payload يُسلسل إلى **JSON** ثم UTF-8 — مرن لكن مكلف.
- **حزم الفيديو** (`SerializeVideoFrame`): صيغة ثنائية مدمجة — `FrameNumber(8) + Timestamp(8) + Flags(1) + بيانات H.264 خام` — بدون JSON وبدون base64 (تحسين مقصود موثّق في الكود).

---

## 4. مسار الاتصال الكامل

### جانب المذيّع (Server)

1. `StreamServer.StartAsync` → `TcpListener` على IP/port محدد.
2. لكل اتصال: `SessionManager.CreateSessionAsync` → فحص IP محظور + rate limit + حد أقصى → إنشاء `ClientSession`.
3. `ClientSession` يشغّل فوراً `SendPacketsAsync` — طابور `Channel<byte[]>` بعمق **1** مع `DropOldest` (أحدث إطار دائماً، بدون تراكم latency).
4. `HandleHandshakeAsync` في `StreamServer`:
   - استقبال `Hello` → إرسال `HelloAck`
   - إذا PIN مضبوط → `AuthRequest` → استقبال `AuthResponse` → مقارنة نصية → `AuthSuccess`/`AuthFailure`
   - إرسال `StreamConfig` (مع `Transport=Rtp`, `Ssrc`, `PayloadType=96` إذا RTP مفعّل)
   - إذا RTP: انتظار `MediaReady` (مهلة 10 ثوانٍ) → إنشاء `RtpMediaSender` خاص بهذا المشاهد → `SetMediaSender`
   - `StartControlLoop` + `StartHeartbeatMonitor` (الأخير معطّل فعلياً)
5. عند جاهزية البث: حدث `ClientStreaming` → المذيّع يلتقط الشاشة (`WgcCapturer`) → يرمّز H.264 (`MediaFoundationEncoder`) → `BroadcastFrameAsync` → `SessionManager.BroadcastToAllAsync` → لكل جلسة `MediaSender.SendAccessUnitAsync`.

### جانب المشاهد (Client)

1. `StreamClient.ConnectAsync` → TCP connect → `PerformHandshakeAsync`:
   - إرسال `Hello` → استقبال `HelloAck` → `AuthRequest`(إن وجد) → إرسال PIN → `AuthSuccess` → `StreamConfig`
   - إذا `Transport == Rtp`: فتح `UdpClient` على منفذ عشوائي → إرسال `MediaReady` بمنفذ المشاهد → إنشاء `RtpMediaReceiver` → طلب keyframe فوري
2. `ReceivePacketsAsync`: حلقة قراءة حزم TCP — `VideoFrame` (مسار TCP) / `Ping`→`Pong` / `Bye`.
3. `FrameReceived` event → `MediaFoundationDecoder` → عرض على الشاشة.
4. عند فقدان الاتصال: `AutoReconnectAsync` بتراجع أسّي (1→60 ثانية).

---

## 5. مسارا نقل الفيديو

### المسار أ: TCP (قديم/احتياطي)

```
Encoder → EncodedFrame → TcpMediaSender → SerializeVideoFrame (ثنائي+CRC)
→ ClientSession._frameChannel (depth=1, DropOldest) → NetworkStream → Client
```

- كل إطار = حزمة بروتوكول كاملة (header 24B + payload).
- TCP يضمن الترتيب لكنHead-of-line blocking: إطار بطيء يؤخر الباقي.
- المشاهد البطيء: طابور depth=1 يسقط الأقدم — جيد للـ latency.

### المسار ب: RTP/UDP (الافتراضي حالياً `TransportMode.Rtp`)

```
Encoder → EncodedFrame (Annex-B H.264)
→ RtpPacketizer (RFC 6184 mode 1: single-NAL صغير / FU-A كبير)
→ RtpMediaSender: Channel بعمق 4 AUs → UdpClient → viewer endpoint
→ RtpMediaReceiver → RtpReceiver (إعادة تجميع + reorder buffer 16 حزمة)
→ EncodedFrame → نفس FrameReceived event
```

- **RTP header**: 12 بايت، version=2, payload type=96, SSRC لكل جلسة، timestamp بساعة 90kHz.
- **FU-A fragmentation** للـ NALs الكبيرة (max payload 1200 بايت).
- **Timestamp**: مشتق من capture ticks بمقياس 90kHz نسبي لأول AU.
- **Overflow**: إذا امتلأ طابور المشاهد → إسقاط أقدم AU كاملة + طلب keyframe (`KeyframeRequired` event → `KeyframeRequestGate` يدمج الطلبات المتتالية → `KeyframeRequest` packet للمذيّع → encoder ينتج IDR).
- **Loss recovery**: `RtpMediaReceiver` يكتشف الفقد → `KeyframeRequested` → نفس المسار.

### لماذا هذا التصميم جيد

- فصل نظيف بين control plane (TCP) و media plane (UDP) — لا head-of-line blocking.
- عزل الأعطال: مشاهد بطيء لا يؤثر على الباقين.
- نفس `EncodedFrame` interface للمسارين — المستهلك لا يهتم بالنقل.

---

## 6. نقاط الضعف والمشاكل المكتشفة

### أمنية (حرجة)

1. **لا تشفير إطلاقاً** — PIN والفيديو معروضة لأي شخص على الشبكة (Wi-Fi مشترك = خطر حقيقي).
2. **PIN كنص صريح** في JSON — يمكن التقاطه بـ Wireshark بسهولة.
3. **CRC32 ليس حماية** — لا يمنع التلاعب، فقط يكشف التلف العرضي.
4. **مقارنة PIN نصية** بدون hashing — حتى لو أُضيف تشفير لاحقاً، الأفضل تخزين hash.
5. **`GenerateSsrc` يستخدم `Random.Shared`** — ليس CSPRNG؛ SSRC قابل للتخمين (أثره محدود لكنه غير مثالي).
6. **UDP media بدون أي مصادقة** — أي جهاز يعرف IP:port المشاهد يستطيع إرسال RTP مزيف (لا يوجد SRTP/DTLS).

### بروتوكول/تصميم

7. **Heartbeat معطّل** في `ClientSession` (معلّق في الكود: "DISABLED to fix connection instability") — كشف المشاهد الميت يعتمد فقط على فشل الكتابة أو `Bye`.
8. **`payloadLength` غير مقيّد** في `DeserializeAsync` — حزمة خبيثة بـ `payloadLength` ضخم قد تسبب allocation كبير (DoS بسيط). يُقرأ `new byte[payloadLength]` مباشرة.
9. **JSON للـ payloads التحكمية** — overhead غير ضروري، لكن مقبول لأنها قليلة.
10. **Sequence number ثابت `static`** في `PacketSerializer` — مشترك بين كل الجلسات والاتجاهين؛ لا مشكلة وظيفية لكنه غير نظيف (وليس per-connection).
11. **`_sequenceNumber` في `SerializeVideoFrame`** نفس الشيء.
12. **Reconnect**: `AutoReconnectAsync` لا يوجد حد أقصى للمحاولات الفاشلة قبل الوصول لـ 60 ثانية — يستمر للأبد حتى 60s backoff (مقصود غالباً).

### أداء

13. **TCP media path**: `SerializeVideoFrame` ينسخ البيانات مرتين (نسخة الحزمة الكاملة + `data.CopyTo`) — مقبول لكن يمكن تحسينه بـ `ArrayPool`.
14. **`DeserializeVideoFrame`** يعمل `ToArray()` — نسخة إضافية لكل إطار.
15. **CRC32 على كل حزمة فيديو** — حسابياً رخيص لكن على مسار UDP/RTP لا يوجد CRC أصلاً (RTP يعتمد على UDP checksum فقط).

---

## 7. توصيات التحسين (مرتبة حسب الأولوية)

### أولوية عالية — الأمان

1. **أضف TLS**: استخدم `SslStream` فوق `TcpClient`/`NetworkStream` — أسهل حل شامل (يشفّر PIN + كل الـ control + TCP media). شهادة self-signed + fingerprint في الواجهة.
2. **أو SRTP/DTLS-SRTP** لمسار RTP — مكتبات مثل `srtp` أو استخدام `SslStream` للـ control + AES-GCM للـ RTP payloads بمفتاح مشتق من PIN/session.
3. **استبدل PIN النصي بـ challenge-response**: `HMAC-SHA256(PIN, challenge)` — الحقول موجودة أصلاً في `AuthPackets` لكن غير مستخدمة.
4. **Hash للـ PIN**: خزّن `SHA256(PIN + salt)` بدل النص الصريح.
5. **قيّد `payloadLength`**: ارفض الحزم > حجم أقصى معقول (مثلاً 10MB) قبل الـ allocation.

### أولوية متوسطة — الموثوقية

6. **أعد تفعيل Heartbeat** بعد إصلاح سبب عدم الاستقرار (أو استبدله بـ TCP keepalive + مراقبة `MediaStatistics` على مسار RTP).
7. **إضافة sequence validation** على مستوى الجلسة (وليس static) لاكتشاف إعادة الترتيب/الحقن.
8. **Timeout على handshake**: حالياً `ReceivePacketAsync` في `HandleHandshakeAsync` بدون مهلة — عميل متصل بلا إرسال قد يبقى معلقاً (يوجد `MediaReadyTimeout` فقط لجزء من الـ handshake).

### أولوية منخفضة — الأداء

9. **`ArrayPool<byte>`** لـ `SerializeVideoFrame` و `DeserializeVideoFrame` لتقليل allocations لكل إطار.
10. **JSON → protobuf/binary** للـ control packets إذا أردت تقليل overhead (أثره صغير).
11. **`RandomNumberGenerator`** بدل `Random.Shared` لـ SSRC.

---

## 8. ملخص تنفيذي

- **البنية**: معمارية نظيفة بفصل control/media plane، واجهة `IMediaSender` موحدة، وإدارة جلسات جيدة مع rate limiting.
- **التشفير**: **غير موجود** — فقط CRC32 للفحص + PIN نصي صريح. على LAN موثوق قد يكون مقبولاً، لكن على أي شبكة غير موثوقة البيانات مكشوفة بالكامل.
- **الإرسال**: مساران — TCP (legacy) و RTP/UDP (افتراضي) مع packetization RFC 6184 وإدارة loss عبر keyframe requests.
- **الاستقبال**: `RtpReceiver` يعيد تجميع AUs مع reorder buffer، و`MediaFoundationDecoder` يفك H.264 للعرض.
- **أهم تحسين مقترح**: إضافة TLS أو SRTP — كل شيء آخر ثانوي مقارنة بانكشاف الفيديو وPIN.
