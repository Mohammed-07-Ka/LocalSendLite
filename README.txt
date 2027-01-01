LocalSend Lite (Portable) — v1.2.0
=================================
GitHub: https://github.com/Mohammed-07-Ka/LocalSendLite

نسخة محمولة وخفيفة جداً من LocalSend لنظام Windows 10/11 (بديل كامل للواجهة الرسومية).

المميزات:
- يشتغل في الخلفية تلقائياً مع ويندوز بدون نافذة سوداء وبأقل استهلاك للرام (~45 MB بدل ~145 MB).
- عند الاستقبال: يقبل الملفات تلقائياً من الأجهزة المقترنة ويصلح تاريخها لتظهر في أعلى قائمة اليوم (Downloads).
- عند الإرسال: خيار "Send as new (today's date & time)" مفعّل افتراضياً — يرسل نسخة مؤقتة بتاريخ اللحظة الحالية (دون تعديل الملف الأصلي) ثم يحذف النسخة المؤقتة فوراً، حتى يظهر الملف حديثاً في أول شاشة الجهاز المستقبل!
- ينسخ الرسائل النصية الواردة تلقائياً إلى الحافظة (Clipboard) مع إشعار.
- واجهة إرسال سريعة وواضحة (DPI-aware):
  1) انقر بالزر الأيمن على أيقونة LocalSend في شريط المهام -> Open LocalSend Lite (أو نقر مزدوج) لفتح الواجهة مباشرة
  2) قائمة الزر الأيمن على أي ملف/مجلد -> Send to -> LocalSend Lite
  3) أزرار Files / Folder / Paste text أو سحب وإفلات الملفات داخل نافذة الإرسال
  4) زر القلب (Heart) بجانب كل جهاز لاقترانه وإضافته/إزالته من المفضلة مباشرة (يقبل ملفاته تلقائياً بدون فتح الطرفية — ولا تنسَ وضع قلب للكمبيوتر مرة واحدة على الهاتف أيضاً لتفعيل القبول التلقائي في الاتجاهين)
  5) بطاقات الأجهزة مع مؤشر Online/Saved لحظي وزر Scan للبحث العميق في الشبكة المحلية
  6) تحديث تلقائي من GitHub: يفحص المستودع العام تلقائياً عند التشغيل وعند فتح الواجهة، ويظهر إشعار ويندوز وشريط تحديث داخل الواجهة (أو زر Check for updates... في قائمة الأيقونة) لتحميل آخر نسخة مباشرة دون USB.
- لا يعتمد على تثبيت برنامج LocalSend العادي (يمكن حذفه بالكامل).
- يتضمن البرنامج أداة localsend-cli.exe وأيقونة LocalSend الرسميين (Apache-2.0 من https://github.com/localsend/localsend).

طريقة النقل إلى أي كمبيوتر ويندوز آخر:
1. انسخ هذا المجلد كاملاً (LocalSendLite) إلى أي مكان في الجهاز الآخر.
2. شغّل Setup.bat مرة واحدة فقط.
   - يسجّل التشغيل التلقائي مع ويندوز، ويضيف اختصار Send to -> LocalSend Lite، ويشغّل البرنامج فوراً.
   - ينشئ كل جهاز تلقائياً هويته المستقلة واسمه الخاص في: %USERPROFILE%\.config\localsend-cli
3. لاقتران جهاز جديد لأول مرة:
   - زر أيمن على أيقونة شريط المهام -> Open CLI console (pair / logs) -> أرسل الملف واضغط P.

ملاحظة:
- يحتاج Windows 10/11 (.NET Framework 4 مدمج أصلاً).
- في جهاز جديد جداً قد يحتاج فقط Microsoft Visual C++ 2015-2022 Redistributable (x64):
    winget install Microsoft.VCRedist.2015+.x64
- تأكد على الجهاز الجديد أن شبكة Wi-Fi مضبوطة على **Private** واسمح لـ `localsend-cli.exe` بالمرور في جدار حماية ويندوز (Windows Firewall) إذا لم يرَ الهاتف الكمبيوتر.
- لإزالة البرنامج: شغّل Uninstall.bat (لا يحذف ملفات Downloads أو إعداداتك).
- لإعادة البناء من المصدر: شغّل source\build.bat.

----------------------------------------------------------------
English quick guide:
1. Copy the entire LocalSendLite folder anywhere on another Windows 10/11 PC.
2. Run Setup.bat once (registers logon task, Send To shortcut, and starts immediately).
3. Fresh-timestamp sending is ON by default (stages a temp copy up to 2 GB with current UTC date/time without modifying originals, then deletes the temp copy immediately).
4. On a new PC, make sure the Wi-Fi network profile is set to Private and allow localsend-cli.exe through Windows Firewall if devices cannot see each other. Hearting a device on the PC enables phone-to-PC auto-accept; also heart the PC once on the phone for direct sharing both ways.
5. To uninstall cleanly (keeps Downloads and config), run Uninstall.bat.
