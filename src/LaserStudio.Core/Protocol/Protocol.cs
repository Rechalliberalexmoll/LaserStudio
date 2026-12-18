namespace LaserStudio.Core.Protocol;

/// <summary>
/// 协议命令字与位定义。
/// 来源：PC 端 diao.jar（examples.She_bei / Quan_ju / mainJFrame）与 APK Engraver v1.1.2
/// （com.yscoco.sculpture.wifi.IssuedData / CMD / DeviceInfoUtil）双向确认。
/// </summary>
public static class Proto
{
    public const byte FrameStartHost = 0xAB;   // 主机 → 设备
    public const byte FrameStartDevice = 0xBA; // 设备 → 主机
    public const int StatusFrameLength = 28;
    public const int MaxDataPacketPayload = 4000;
    public const int JobHeaderPayloadLength = 34; // 0x64 负载（不含头与校验），整帧长 40
    public const int JobBufferPrefix = 34;        // 逻辑任务缓冲起始偏移，0x64 里固定填 34

    // 命令字（数字来自 APK CMD 枚举，与 PC 端命令字一一对应）
    public const byte CmdQuery = 0x01;              // readDeviceInfo
    public const byte CmdRotaryOn = 0x02;           // openCrossLight  （PC 称“滚轴开”，实为十字定位灯）
    public const byte CmdRotaryOff = 0x03;          // offCrossLight
    public const byte CmdPreviewOn = 0x04;          // startZoneLocation 区域定位
    public const byte CmdCenterLocation = 0x05;     // startCenterLocation 中心定位
    public const byte CmdPreviewOff = 0x06;         // stopLocation
    public const byte CmdStop = 0x07;               // stop
    public const byte CmdPause = 0x08;              // pause
    public const byte CmdResume = 0x09;             // goOn
    public const byte CmdEnterIap = 0x0A;           // upgrade
    public const byte CmdSetPowerSpeed = 0x0B;      // depthPower(led功率, 100-深度)
    public const byte CmdSetWeakPrecision = 0x0C;   // machineParameter(弱光, 精度)
    public const byte CmdReset = 0x0D;              // initializationState
    public const byte CmdMove = 0x0E;               // moveCmd(x, y) 移动光头
    public const byte CmdBackOrigin = 0x0F;         // backOrigin 回原点
    public const byte CmdStart = 0x10;              // startSculptingOffline 开始脱机雕刻
    public const byte CmdSimulatePoints = 0x11;     // simulationSculpture 模拟点流
    public const byte CmdSmartOn = 0x14;            // onSmart 开启智能定位（APK 新增）
    public const byte CmdSmartOff = 0x15;           // offSmart 关闭智能定位（APK 新增）
    public const byte CmdLaser1064On = 0x16;        // onLaser
    public const byte CmdLaser1064Off = 0x17;       // offLaser
    public const byte CmdClearFlashAndJob = 0x64;   // flashRead 清 Flash + 任务头（34 字节）
    public const byte CmdDataPacket = 0x65;         // writeData 数据包（seq + ≤4000B）
    public const byte CmdRealtimeData = 0x66;       // realTimeSculpture 实时数据
    public const byte CmdIapFlash = 0x67;           // iapFlash（APK 中用于固件刷写；PC 端用作清 Flash）
    public const byte CmdClearFlash = 0x67;
    public const byte CmdFactoryReset = 0x69;       // restart 重启/复位

    // 状态1（byte[21]）位定义，名称取自 APK DeviceInfoUtil（比 PC 端命名准确）
    public const int Flag1Iap = 0x01;                // 引导/IAP 模式（PC: zhuang_tai1==1）
    public const int Flag1Paused = 0x02;             // 暂停 cutStatus
    public const int Flag1RealtimeEngraving = 0x04;  // 实时雕刻中 realTimeCut
    public const int Flag1OfflineEngraving = 0x08;   // 脱机雕刻中 offlineCut
    public const int Flag1Engraving = 0x10;          // 雕刻中 progressCut
    public const int Flag1Simulating = 0x20;         // 模拟雕刻中 simulationCut
    public const int Flag1Previewing = 0x40;         // 区域定位/预览中 regionalPositioning
    public const int Flag1CrossLight = 0x80;         // 十字定位灯开（PC 端误标为“滚轴”）

    // 状态2（byte[22]）：bit7 iapClear；bit4..3 精度；低 3 位 state
    public const int Flag2IapClearing = 0x80;
    public const int StateIdle = 0;
    public const int StateBusy = 1;
    public const int StateWaitingData = 2;
    public const int StateDataReceived = 3;
    public const int Flag2Laser1064 = 0x40;

    // 机型（byte[23]）位定义
    public const int MachineWeakLight = 0x01;    // 弱光可调
    public const int MachinePrecision = 0x02;    // 精度档位
    public const int MachineSimulate = 0x04;     // 支持模拟雕刻
    public const int MachineIntelligent = 0x08;  // 支持智能定位（PC 端未识别该位）
    public const int MachineRotary = 0x10;       // 滚轴（旋转附件）
    public const int MachineLaser1064 = 0x20;    // 1064 激光

    public const int RepeatFlag1064 = 0x80;
}
