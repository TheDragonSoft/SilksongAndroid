using System;
using System.Collections.Generic;
using System.Reflection;

[assembly: AssemblyTitle("SharpDX.DirectInput")]
[assembly: AssemblyVersion("4.2.0.0")]
[assembly: AssemblyFileVersion("4.2.0.0")]

namespace SharpDX.DirectInput
{
    public enum DeviceType
    {
        Device = 17,
        Mouse = 18,
        Keyboard = 19,
        Joystick = 20,
        Gamepad = 21,
        Driving = 22,
        Flight = 23,
        FirstPerson = 24,
        ControlDevice = 25,
        ScreenPointer = 26,
        Remote = 27,
        Supplemental = 28
    }

    [Flags]
    public enum DeviceEnumerationFlags
    {
        AllDevices = 0,
        AttachedOnly = 1,
        ForceFeedback = 256,
        IncludeAliases = 65536,
        IncludePhantoms = 131072,
        IncludeHidden = 262144
    }

    public class DeviceInstance
    {
        public Guid InstanceGuid;
        public string InstanceName;

        public DeviceInstance()
        {
            InstanceGuid = Guid.Empty;
            InstanceName = string.Empty;
        }
    }

    public class DirectInput : IDisposable
    {
        public DirectInput() { }
        public DirectInput(IntPtr nativePtr) { }

        public IList<DeviceInstance> GetDevices()
        {
            return new List<DeviceInstance>();
        }

        public IList<DeviceInstance> GetDevices(DeviceType deviceType, DeviceEnumerationFlags deviceEnumFlags)
        {
            return new List<DeviceInstance>();
        }

        public void Dispose() { }
    }
}
