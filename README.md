# CamHeight Reconstructed

โปรแกรม WPF สำหรับปรับค่ากล้องของ `heroesofnewerth.exe` โดยสร้างใหม่จากการวิเคราะห์โปรแกรมอ้างอิงด้วย REA และการถอดโครงสร้าง managed assembly

## วิธีใช้

1. เปิดเกม HoN Reborn (โปรเซส `heroesofnewerth.exe`) และเข้าแมพให้เรียบร้อย
2. คลิกขวา `publish/ACD_HoN_Reborn.exe` แล้วเลือก **Run as administrator**
3. กรอกค่าตัวเลขตั้งแต่ `20` ถึง `80` โดยรองรับทศนิยม
4. กด **Apply value** หรือกด Enter เพื่อใช้ค่า และกด **Turn off** เพื่อหยุดการคงค่า

ค่าที่ต่ำกว่า `20` หรือสูงกว่า `80` จะไม่สามารถ Apply ได้

หากเกมอัปเดตและตำแหน่งคำสั่งใน `shared.dll` เปลี่ยน โปรแกรมอาจหา signature ไม่พบและจำเป็นต้องอัปเดตโค้ดใน `MemoryHook.cs`

## สร้างโปรแกรมจากซอร์ส

ต้องมี .NET 8 SDK จากนั้นรัน:

```powershell
dotnet build .\CamHeight_x64.csproj -c Release
dotnet publish .\CamHeight_x64.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish
```

## หมายเหตุด้านความปลอดภัย

โปรแกรมจะเปิดและเขียนหน่วยความจำของ `heroesofnewerth.exe` เมื่อกด Apply จึงควรใช้เฉพาะกับโปรแกรม/บัญชีที่คุณมีสิทธิ์ และอาจถูกระบบป้องกันโกงหรือแอนติไวรัสแจ้งเตือน
