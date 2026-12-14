using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace CamHeight;

public sealed class MemoryHook : IDisposable
{
	private sealed class HookSite
	{
		public long HookAddr;

		public long CaveAddr;

		public long HookRva;

		public byte StoreModrm = 129;

		public byte[] OrigBytes = new byte[8];
	}

	private struct MEMORY_BASIC_INFORMATION64
	{
		public ulong BaseAddress;

		public ulong AllocationBase;

		public uint AllocationProtect;

		public uint Alignment1;

		public ulong RegionSize;

		public uint State;

		public uint Protect;

		public uint Type;

		public uint Alignment2;
	}

	// juvio.exe is only the parent launcher process; the game (and shared.dll) runs in heroesofnewerth.exe.
	private const string GameProcessName = "heroesofnewerth";

	private const uint PROCESS_ALL = 2035711u;

	private const uint MEM_COMMIT = 4096u;

	private const uint MEM_RESERVE = 8192u;

	private const uint PAGE_EXECUTE_READWRITE = 64u;

	private const uint MEM_RELEASE = 32768u;

	private static readonly byte[] WriterPattern = new byte[8] { 243, 15, 17, 129, 220, 1, 0, 0 };

	private const uint PROCESS_QUERY_LIMITED = 4096u;

	private nint _handle = IntPtr.Zero;

	private long _heightSlotAddr;

	private long _sharedBase;

	private long _sharedEnd;

	private float _currentHeight;

	private int _pid;

	private bool _active;

	private int _maintainTicks;

	private int _driftTicks;

	private int _mapStableTicks;

	private readonly List<HookSite> _hooks = new List<HookSite>();

	private readonly List<long> _heightFieldAddrs = new List<long>();

	private readonly List<long> _clampPatchAddrs = new List<long>();

	private readonly List<byte[]> _clampPatchOrig = new List<byte[]>();

	private readonly List<long> _players = new List<long>();

	private bool _plantInModule;

	private const int OffPlantDist = 0;

	private const int OffPlantMax = 8;

	private const int OffPlantFov = 16;

	private const int OffPlantPlayer = 24;

	private long _setupCamAddr;

	private float _vanillaFov = 58f;

	private float _vanillaMax = 3800f;

	private readonly List<long> _fovLoads = new List<long>();

	private readonly List<long> _maxLoads = new List<long>();

	private readonly List<long> _distLoads = new List<long>();

	private readonly List<long> _fovSlots = new List<long>();

	private readonly List<long> _maxSlots = new List<long>();

	public bool IsActive => _active;

	public int? ProcessId
	{
		get
		{
			if (_handle == IntPtr.Zero)
			{
				return null;
			}
			return _pid;
		}
	}

	public long HookRva
	{
		get
		{
			if (_hooks.Count <= 0)
			{
				return 0L;
			}
			return _hooks[0].HookRva;
		}
	}

	public float CurrentHeight => _currentHeight;

	private static bool IsWriterInstr(byte[] buf, int i)
	{
		if (i + 8 > buf.Length || buf[i] != 243 || buf[i + 1] != 15 || buf[i + 6] != 0 || buf[i + 7] != 0)
		{
			return false;
		}
		byte b = buf[i + 2];
		if (b != 16 && b != 17)
		{
			return false;
		}
		if (buf[i + 3] >> 6 != 2)
		{
			return false;
		}
		uint num = BitConverter.ToUInt32(buf, i + 4);
		if (num != 476)
		{
			return num == 472;
		}
		return true;
	}

	private static byte[] BuildWriterBytes(byte modrm)
	{
		byte[] obj = new byte[8] { 243, 15, 17, 0, 220, 1, 0, 0 };
		obj[3] = modrm;
		return obj;
	}

	private static bool IsUpdateCamPrologue(byte[] buf, int i = 0)
	{
		if (buf == null || i + 8 > buf.Length)
		{
			return false;
		}
		if (buf[i] == 72 && buf[i + 1] == 139 && buf[i + 2] == 217 && buf[i + 3] == 15 && buf[i + 4] == 41 && buf[i + 5] == 124 && buf[i + 6] == 36)
		{
			return buf[i + 7] == 32;
		}
		return false;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint OpenProcess(uint access, bool inherit, int pid);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool CloseHandle(nint h);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint VirtualAllocEx(nint h, nint addr, nuint size, uint type, uint protect);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool VirtualFreeEx(nint h, nint addr, nuint size, uint type);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool WriteProcessMemory(nint h, nint addr, byte[] buf, int n, out int w);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool ReadProcessMemory(nint h, nint addr, byte[] buf, int n, out int r);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool VirtualProtectEx(nint h, nint addr, nuint size, uint prot, out uint old);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool FlushInstructionCache(nint h, nint addr, nuint size);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool IsWow64Process(nint hProcess, out bool wow64Process);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint VirtualQueryEx(nint hProcess, nint lpAddress, out MEMORY_BASIC_INFORMATION64 lpBuffer, nint dwLength);

	public static Process? FindGame()
	{
		try
		{
			return Process.GetProcessesByName(GameProcessName).OrderByDescending(delegate(Process p)
			{
				try
				{
					return p.WorkingSet64;
				}
				catch
				{
					return 0L;
				}
			}).FirstOrDefault();
		}
		catch
		{
			return null;
		}
	}

	public static bool TryGetSharedModule(Process proc, out long sharedBase, out long sharedEnd)
	{
		string sharedPath;
		return TryGetSharedModule(proc, out sharedBase, out sharedEnd, out sharedPath);
	}

	public static bool TryGetSharedModule(Process proc, out long sharedBase, out long sharedEnd, out string sharedPath)
	{
		sharedBase = 0L;
		sharedEnd = 0L;
		sharedPath = "";
		try
		{
			proc.Refresh();
			foreach (ProcessModule module in proc.Modules)
			{
				if (module.ModuleName.Equals("shared.dll", StringComparison.OrdinalIgnoreCase))
				{
					sharedBase = ((IntPtr)module.BaseAddress).ToInt64();
					sharedEnd = sharedBase + module.ModuleMemorySize;
					try
					{
						sharedPath = module.FileName ?? "";
					}
					catch
					{
						sharedPath = "";
					}
					return true;
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private static bool TryCopyPeRva(byte[] pe, long rva, byte[] dest)
	{
		if (pe == null || pe.Length < 64 || dest == null || dest.Length == 0)
		{
			return false;
		}
		try
		{
			int num = BitConverter.ToInt32(pe, 60);
			int num2 = BitConverter.ToUInt16(pe, num + 6);
			int num3 = BitConverter.ToUInt16(pe, num + 20);
			int num4 = num + 24 + num3;
			for (int i = 0; i < num2; i++)
			{
				int num5 = num4 + i * 40;
				if (num5 + 24 > pe.Length)
				{
					break;
				}
				int val = BitConverter.ToInt32(pe, num5 + 8);
				int num6 = BitConverter.ToInt32(pe, num5 + 12);
				int val2 = BitConverter.ToInt32(pe, num5 + 16);
				int num7 = BitConverter.ToInt32(pe, num5 + 20);
				int num8 = Math.Max(val, val2);
				if (rva >= num6 && rva < num6 + num8)
				{
					int num9 = num7 + (int)(rva - num6);
					if (num9 < 0 || num9 + dest.Length > pe.Length)
					{
						return false;
					}
					Array.Copy(pe, num9, dest, 0, dest.Length);
					return true;
				}
			}
		}
		catch
		{
		}
		return false;
	}

	public static long GetSharedBase(Process proc)
	{
		if (!TryGetSharedModule(proc, out var sharedBase, out var _))
		{
			return 0L;
		}
		return sharedBase;
	}

	public static bool IsProcess64Bit(Process proc)
	{
		if (!Environment.Is64BitOperatingSystem)
		{
			return false;
		}
		try
		{
			nint num = OpenProcess(4096u, inherit: false, proc.Id);
			if (num == IntPtr.Zero)
			{
				return true;
			}
			try
			{
				if (!IsWow64Process(num, out var wow64Process))
				{
					return true;
				}
				return !wow64Process;
			}
			finally
			{
				CloseHandle(num);
			}
		}
		catch
		{
			return Environment.Is64BitProcess;
		}
	}

	public static string? GetBitnessMismatchMessage(Process proc)
	{
		bool flag = IsProcess64Bit(proc);
		bool is64BitProcess = Environment.Is64BitProcess;
		if (flag == is64BitProcess)
		{
			return null;
		}
		if (!flag)
		{
			return "เกมเป\u0e47น 32-bit — ใช\u0e49 CamHeight_x86.exe";
		}
		return "เกมเป\u0e47น 64-bit — ใช\u0e49 CamHeight_x64.exe";
	}

	public static string GetJuvioBitnessLabel(Process proc)
	{
		if (!IsProcess64Bit(proc))
		{
			return "32-bit";
		}
		return "64-bit";
	}

	private static bool Read(nint h, long addr, byte[] buf)
	{
		if (ReadProcessMemory(h, (nint)addr, buf, buf.Length, out var r))
		{
			return r == buf.Length;
		}
		return false;
	}

	private static bool Write(nint h, long addr, byte[] data)
	{
		if (WriteProcessMemory(h, (nint)addr, data, data.Length, out var w))
		{
			return w == data.Length;
		}
		return false;
	}

	private static bool ProtectWrite(nint h, long addr, byte[] data)
	{
		if (!VirtualProtectEx(h, (nint)addr, 4096u, 64u, out var _))
		{
			return false;
		}
		if (!Write(h, addr, data))
		{
			return false;
		}
		FlushInstructionCache(h, (nint)addr, (nuint)data.Length);
		return true;
	}

	private static bool IsHooked(byte[] bytes)
	{
		if (bytes.Length >= 1)
		{
			return bytes[0] == 233;
		}
		return false;
	}

	private static bool FitsRel32(long from, long to)
	{
		long num = to - (from + 5);
		if (num >= int.MinValue)
		{
			return num <= int.MaxValue;
		}
		return false;
	}

	private static bool IsOurHookPadding(byte[] bytes, int offset = 0)
	{
		if (bytes.Length >= offset + 8 && bytes[offset] == 233 && bytes[offset + 5] == 144 && bytes[offset + 6] == 144)
		{
			return bytes[offset + 7] == 144;
		}
		return false;
	}

	private static bool IsCamHeightShellcode(nint h, long addr)
	{
		byte[] array = new byte[24];
		if (!Read(h, addr, array))
		{
			return false;
		}
		if (array[0] == 80 && array[1] == 81 && array[2] == 82)
		{
			return true;
		}
		if (array[0] == 72 && array[1] == 184 && array[10] == 243 && array[11] == 15 && array[12] == 16 && array[13] == 0 && array[14] == 243 && array[15] == 15 && array[16] == 17)
		{
			uint num = BitConverter.ToUInt32(array, 18);
			if (num != 476)
			{
				return num == 472;
			}
			return true;
		}
		return false;
	}

	private static bool IsOrphanWriterHook(nint h, long siteAddr, long sharedBase, long sharedEnd)
	{
		byte[] array = new byte[8];
		if (!Read(h, siteAddr, array) || !IsOurHookPadding(array))
		{
			return false;
		}
		long num = siteAddr + 5 + BitConverter.ToInt32(array, 4);
		if (num < sharedBase || num >= sharedEnd)
		{
			if (!IsCamHeightShellcode(h, num))
			{
				return !Read(h, num, new byte[4]);
			}
			return true;
		}
		return IsCamHeightShellcode(h, num);
	}

	private static void AddWriterRva(List<long> rvas, long rva)
	{
		if (!rvas.Contains(rva))
		{
			rvas.Add(rva);
		}
	}

	private static List<long> FindAllWriterRvas(nint h, long sharedBase, long sharedEnd)
	{
		List<long> list = new List<long>();
		byte[] array = new byte[65536];
		for (long num = sharedBase; num < sharedEnd; num += 65528)
		{
			if (!ReadProcessMemory(h, (nint)num, array, array.Length, out var r))
			{
				continue;
			}
			for (int i = 0; i <= r - WriterPattern.Length; i++)
			{
				if (IsWriterInstr(array, i))
				{
					AddWriterRva(list, num + i - sharedBase);
				}
			}
		}
		for (long num2 = sharedBase; num2 < sharedEnd; num2 += 65528)
		{
			if (!ReadProcessMemory(h, (nint)num2, array, array.Length, out var r2))
			{
				continue;
			}
			for (int j = 0; j <= r2 - 8; j++)
			{
				if (IsOurHookPadding(array, j))
				{
					long num3 = num2 + j;
					long rva = num3 - sharedBase;
					long addr = num3 + 5 + BitConverter.ToInt32(array, j + 1);
					if (IsCamHeightShellcode(h, addr))
					{
						AddWriterRva(list, rva);
					}
				}
			}
		}
		if (list.Count == 0)
		{
			for (long num4 = sharedBase; num4 < sharedEnd; num4 += 65528)
			{
				if (!ReadProcessMemory(h, (nint)num4, array, array.Length, out var r3))
				{
					continue;
				}
				for (int k = 0; k <= r3 - 8; k++)
				{
					if (IsOurHookPadding(array, k))
					{
						long num5 = num4 + k;
						if (IsOrphanWriterHook(h, num5, sharedBase, sharedEnd))
						{
							AddWriterRva(list, num5 - sharedBase);
						}
					}
				}
			}
		}
		list.Sort();
		return list;
	}

	private static List<long> FindUpdateCamRvas(nint h, long sharedBase, long sharedEnd)
	{
		List<long> list = new List<long>();
		byte[] array = new byte[65536];
		for (long num = sharedBase; num < sharedEnd; num += 65528)
		{
			if (!ReadProcessMemory(h, (nint)num, array, array.Length, out var r) || r < 128)
			{
				continue;
			}
			for (int i = 0; i <= r - 8; i++)
			{
				if (!IsUpdateCamPrologue(array, i))
				{
					continue;
				}
				int num2 = Math.Min(r - 7, i + 120);
				for (int j = i; j <= num2; j++)
				{
					if (array[j] == 102 && array[j + 1] == 133 && array[j + 2] == 131 && array[j + 3] == 2 && array[j + 4] == 1 && array[j + 5] == 0 && array[j + 6] == 0)
					{
						AddWriterRva(list, num + i - sharedBase);
						break;
					}
				}
			}
		}
		return list;
	}

	private static List<long> ResolveAllHeightFieldAddrs(nint h, long sharedBase, long sharedEnd)
	{
		List<long> list = new List<long>();
		string[] array = new string[3] { "F3 0F 10 0D ?? ?? ?? ?? 48 8D 4D C0 FF 15 ?? ?? ?? ?? 48 8D B3 1C 01 00 00", "F3 0F 10 0D ?? ?? ?? ?? 48 8D 4D C0 FF 15 ?? ?? ?? ?? 48 8D B3 ?? ?? ?? ??", "F3 0F 10 0D ?? ?? ?? ?? 48 8D 4D C0" };
		for (int i = 0; i < array.Length; i++)
		{
			byte?[] array2 = (from x in array[i].Split(' ')
				select (x == "??") ? ((byte?)null) : new byte?(byte.Parse(x, NumberStyles.HexNumber))).ToArray();
			byte[] array3 = new byte[65536];
			for (long num = sharedBase; num < sharedEnd; num += 65536 - array2.Length)
			{
				if (!ReadProcessMemory(h, (nint)num, array3, array3.Length, out var r) || r < array2.Length)
				{
					continue;
				}
				for (int num2 = 0; num2 <= r - array2.Length; num2++)
				{
					bool flag = true;
					for (int num3 = 0; num3 < array2.Length; num3++)
					{
						if (array2[num3].HasValue && array3[num2 + num3] != array2[num3])
						{
							flag = false;
							break;
						}
					}
					if (!flag)
					{
						continue;
					}
					int num4 = BitConverter.ToInt32(array3, num2 + 4);
					long num5 = num + num2 + 8 + num4;
					if (num5 < sharedBase || num5 >= sharedEnd || list.Contains(num5))
					{
						continue;
					}
					byte[] array4 = new byte[4];
					if (Read(h, num5, array4))
					{
						float num6 = BitConverter.ToSingle(array4, 0);
						if (num6 >= 30f && num6 <= 80f)
						{
							list.Add(num5);
						}
					}
				}
			}
		}
		return list;
	}

	private static long AllocNear(nint h, long nearAddr, nuint size)
	{
		long[] array = new long[13]
		{
			0L, 65536L, -65536L, 131072L, -131072L, 327680L, -327680L, 1048576L, -1048576L, 2097152L,
			-2097152L, 4194304L, -4194304L
		};
		foreach (long num in array)
		{
			long num2 = nearAddr + num;
			if (num2 > 0)
			{
				long num3 = ((IntPtr)VirtualAllocEx(h, (nint)num2, size, 12288u, 64u)).ToInt64();
				if (num3 != 0L)
				{
					return num3;
				}
			}
		}
		return ((IntPtr)VirtualAllocEx(h, IntPtr.Zero, size, 12288u, 64u)).ToInt64();
	}

	private static long AllocCaveNearHook(nint h, long hookAddr)
	{
		for (int i = 0; i <= 512; i++)
		{
			long[] array = new long[2] { 1L, -1L };
			foreach (long num in array)
			{
				if (i == 0 && num < 0)
				{
					continue;
				}
				long num2 = hookAddr + num * i * 65536;
				if (num2 <= 0)
				{
					continue;
				}
				long num3 = ((IntPtr)VirtualAllocEx(h, (nint)num2, 2048u, 12288u, 64u)).ToInt64();
				if (num3 != 0L)
				{
					if (FitsRel32(hookAddr, num3))
					{
						return num3;
					}
					VirtualFreeEx(h, (nint)num3, UIntPtr.Zero, 32768u);
				}
			}
		}
		return 0L;
	}

	private static bool TryDecodeCaveModrm(nint h, long caveAddr, out byte storeModrm)
	{
		storeModrm = 131;
		byte[] array = new byte[64];
		if (!Read(h, caveAddr, array) || array[0] != 80 || array[1] != 81 || array[2] != 82)
		{
			return false;
		}
		int num = 3;
		int num2 = 3;
		if (array[num] == 72 && array[num + 1] == 137 && array[num + 2] == 218)
		{
			num2 = 3;
			num += 3;
		}
		else if (array[num] == 72 && array[num + 1] == 137 && array[num + 2] == 242)
		{
			num2 = 6;
			num += 3;
		}
		else if (array[num] == 72 && array[num + 1] == 137 && array[num + 2] == 250)
		{
			num2 = 7;
			num += 3;
		}
		else if (array[num] == 72 && array[num + 1] == 139 && array[num + 2] == 20 && array[num + 3] == 36)
		{
			num2 = 2;
			num += 4;
		}
		else if (array[num] == 72 && array[num + 1] == 139 && array[num + 2] == 84 && array[num + 3] == 36 && array[num + 4] == 8)
		{
			num2 = 1;
			num += 5;
		}
		else
		{
			if (array[num] != 72 || array[num + 1] != 139 || array[num + 2] != 84 || array[num + 3] != 36 || array[num + 4] != 16)
			{
				return false;
			}
			num2 = 0;
			num += 5;
		}
		if (array[num] != 72 || array[num + 1] != 185)
		{
			return false;
		}
		num += 10;
		if (array[num] != 243 || array[num + 1] != 15 || array[num + 2] != 16)
		{
			return false;
		}
		int num3 = (array[num + 3] >> 3) & 7;
		storeModrm = (byte)(0x80 | (num3 << 3) | num2);
		return true;
	}

	private static bool TryReuseExistingCave(nint h, long hookAddr, byte[] site, long myHeightAddr, ref byte storeModrm, byte[] origBytes, out long caveAddr)
	{
		caveAddr = 0L;
		if (!IsHooked(site) && !IsOurHookPadding(site))
		{
			return false;
		}
		long num = ReadJumpTarget(hookAddr, site);
		if (num == 0L)
		{
			return false;
		}
		if (!IsCamHeightShellcode(h, num))
		{
			return false;
		}
		TryDecodeCaveModrm(h, num, out storeModrm);
		caveAddr = num;
		long returnAddr = hookAddr + 8;
		byte[] replay = (IsUpdateCamPrologue(origBytes) ? origBytes : null);
		return ProtectWrite(h, caveAddr, BuildShellcode(myHeightAddr, returnAddr, storeModrm, replay));
	}

	private static byte[] BuildShellcode(long myHeightAddr, long returnAddr, byte storeModrm, byte[] replay = null)
	{
		int num = storeModrm & 7;
		int num2 = (storeModrm >> 3) & 7;
		List<byte> list = new List<byte>(80);
		list.Add(80);
		list.Add(81);
		list.Add(82);
		switch (num)
		{
		case 0:
			list.AddRange(new byte[5] { 72, 139, 84, 36, 16 });
			break;
		case 1:
			list.AddRange(new byte[5] { 72, 139, 84, 36, 8 });
			break;
		case 2:
			list.AddRange(new byte[4] { 72, 139, 20, 36 });
			break;
		case 3:
			list.AddRange(new byte[3] { 72, 137, 218 });
			break;
		case 6:
			list.AddRange(new byte[3] { 72, 137, 242 });
			break;
		case 7:
			list.AddRange(new byte[3] { 72, 137, 250 });
			break;
		default:
			list.AddRange(new byte[3] { 72, 137, 218 });
			break;
		}
		list.Add(72);
		list.Add(185);
		list.AddRange(BitConverter.GetBytes(myHeightAddr));
		list.Add(243);
		list.Add(15);
		list.Add(16);
		list.Add((byte)(1 | (num2 << 3)));
		list.Add(243);
		list.Add(15);
		list.Add(17);
		list.Add((byte)(0x82 | (num2 << 3)));
		list.Add(220);
		list.Add(1);
		list.Add(0);
		list.Add(0);
		list.Add(243);
		list.Add(15);
		list.Add(17);
		list.Add((byte)(0x82 | (num2 << 3)));
		list.Add(216);
		list.Add(1);
		list.Add(0);
		list.Add(0);
		list.Add(72);
		list.Add(185);
		list.AddRange(BitConverter.GetBytes(myHeightAddr + 8));
		list.Add(72);
		list.Add(137);
		list.Add(17);
		list.AddRange(new byte[9] { 102, 129, 138, 2, 1, 0, 0, 0, 16 });
		list.Add(90);
		list.Add(89);
		list.Add(88);
		if (replay != null && replay.Length != 0)
		{
			list.AddRange(replay);
		}
		list.Add(byte.MaxValue);
		list.Add(37);
		list.Add(0);
		list.Add(0);
		list.Add(0);
		list.Add(0);
		list.AddRange(BitConverter.GetBytes(returnAddr));
		return list.ToArray();
	}

	private static byte[] BuildJump(long from, long to)
	{
		int num = (int)(to - (from + 5));
		byte[] obj = new byte[8] { 233, 0, 0, 0, 0, 144, 144, 144 };
		obj[1] = (byte)num;
		obj[2] = (byte)(num >> 8);
		obj[3] = (byte)(num >> 16);
		obj[4] = (byte)(num >> 24);
		return obj;
	}

	private static long ReadJumpTarget(long from, byte[] jump8)
	{
		if (jump8.Length < 5 || jump8[0] != 233)
		{
			return 0L;
		}
		return from + 5 + BitConverter.ToInt32(jump8, 1);
	}

	private bool IsHookSiteHealthy(HookSite hook)
	{
		try
		{
			byte[] array = new byte[8];
			if (!Read(_handle, hook.HookAddr, array) || !IsHooked(array))
			{
				return false;
			}
			return ReadJumpTarget(hook.HookAddr, array) == hook.CaveAddr;
		}
		catch
		{
			return false;
		}
	}

	private bool AreHooksHealthy()
	{
		if (!_active || _hooks.Count == 0 || _handle == IntPtr.Zero)
		{
			return false;
		}
		foreach (HookSite hook in _hooks)
		{
			if (!IsHookSiteHealthy(hook))
			{
				return false;
			}
		}
		return true;
	}

	private bool RefreshHeightFieldAddrs()
	{
		if (_handle == IntPtr.Zero || _sharedBase == 0L)
		{
			return false;
		}
		List<long> list = ResolveAllHeightFieldAddrs(_handle, _sharedBase, _sharedEnd);
		if (list.Count == 0)
		{
			return false;
		}
		_heightFieldAddrs.Clear();
		_heightFieldAddrs.AddRange(list);
		return true;
	}

	private bool IsGameAlive()
	{
		try
		{
			Process process = FindGame();
			return process != null && process.Id == _pid;
		}
		catch
		{
			return false;
		}
	}

	private static string ReadAsciiZ(nint h, long addr, int max)
	{
		byte[] array = new byte[max];
		if (!Read(h, addr, array))
		{
			return "";
		}
		int num = Array.IndexOf(array, (byte)0);
		if (num < 0)
		{
			num = array.Length;
		}
		return Encoding.ASCII.GetString(array, 0, num);
	}

	private long FindExportRva(string needle)
	{
		byte[] array = new byte[64];
		if (!Read(_handle, _sharedBase, array) || array[0] != 77 || array[1] != 90)
		{
			return 0L;
		}
		int num = BitConverter.ToInt32(array, 60);
		byte[] array2 = new byte[256];
		if (!Read(_handle, _sharedBase + num, array2))
		{
			return 0L;
		}
		int num2 = BitConverter.ToInt32(array2, 136);
		if (num2 <= 0)
		{
			return 0L;
		}
		byte[] array3 = new byte[40];
		if (!Read(_handle, _sharedBase + num2, array3))
		{
			return 0L;
		}
		int num3 = BitConverter.ToInt32(array3, 24);
		int num4 = BitConverter.ToInt32(array3, 20);
		if (num3 <= 0 || num3 > 20000 || num4 <= 0 || num4 > 20000)
		{
			return 0L;
		}
		int num5 = BitConverter.ToInt32(array3, 28);
		int num6 = BitConverter.ToInt32(array3, 32);
		int num7 = BitConverter.ToInt32(array3, 36);
		byte[] array4 = new byte[num3 * 4];
		byte[] array5 = new byte[num3 * 2];
		byte[] array6 = new byte[num4 * 4];
		if (!Read(_handle, _sharedBase + num6, array4) || !Read(_handle, _sharedBase + num7, array5) || !Read(_handle, _sharedBase + num5, array6))
		{
			return 0L;
		}
		for (int i = 0; i < num3; i++)
		{
			int num8 = BitConverter.ToInt32(array4, i * 4);
			if (ReadAsciiZ(_handle, _sharedBase + num8, 160).IndexOf(needle, StringComparison.Ordinal) < 0)
			{
				continue;
			}
			int num9 = BitConverter.ToUInt16(array5, i * 2);
			if (num9 >= 0 && num9 < num4)
			{
				int num10 = BitConverter.ToInt32(array6, num9 * 4);
				if (num10 > 0)
				{
					return num10;
				}
			}
		}
		return 0L;
	}

	private List<(long insn, long target, float value)> CollectRipMovss(long fnAbs, int maxBytes)
	{
		List<(long, long, float)> list = new List<(long, long, float)>();
		if (fnAbs == 0L || maxBytes < 8)
		{
			return list;
		}
		byte[] array = new byte[maxBytes];
		if (!ReadProcessMemory(_handle, (nint)fnAbs, array, array.Length, out var r) || r < 8)
		{
			return list;
		}
		if (r < array.Length)
		{
			byte[] array2 = new byte[r];
			Array.Copy(array, array2, r);
			array = array2;
		}
		long num = fnAbs - _sharedBase;
		for (int i = 0; i <= array.Length - 8; i++)
		{
			if (array[i] != 243 || array[i + 1] != 15 || array[i + 2] != 16 || (array[i + 3] & 0xC7) != 5)
			{
				continue;
			}
			int num2 = BitConverter.ToInt32(array, i + 4);
			long num3 = num + i + 8 + num2;
			if (num3 >= 0 && num3 < _sharedEnd - _sharedBase)
			{
				float num4 = ReadFloat(_handle, _sharedBase + num3);
				if (!float.IsNaN(num4) && !float.IsInfinity(num4))
				{
					list.Add((fnAbs + i, _sharedBase + num3, num4));
				}
			}
		}
		return list;
	}

	private static void AddUnique(List<long> list, long addr)
	{
		if (addr != 0L && !list.Contains(addr))
		{
			list.Add(addr);
		}
	}

	private bool TryResolveCamLayout()
	{
		_fovLoads.Clear();
		_maxLoads.Clear();
		_distLoads.Clear();
		_fovSlots.Clear();
		_maxSlots.Clear();
		_setupCamAddr = 0L;
		long num = FindExportRva("SetupCamera@CPlayer");
		if (num == 0L)
		{
			return false;
		}
		_setupCamAddr = _sharedBase + num;
		List<(long insn, long target, float value)> list = CollectRipMovss(_setupCamAddr, 2048);
		List<(long, long, float)> list2 = new List<(long, long, float)>();
		List<(long, long, float)> list3 = new List<(long, long, float)>();
		foreach (var item in list)
		{
			if (item.value > 35f && item.value < 90f)
			{
				list2.Add(item);
			}
			else if (item.value >= 2500f && item.value <= 15000f)
			{
				list3.Add(item);
			}
		}
		if (list2.Count == 0 || list3.Count == 0)
		{
			return false;
		}
		float num2 = float.MaxValue;
		float num3 = 0f;
		foreach (var item2 in list3)
		{
			if (item2.Item3 < num2)
			{
				num2 = item2.Item3;
			}
			if (item2.Item3 > num3)
			{
				num3 = item2.Item3;
			}
		}
		if (num3 < 3500f)
		{
			num3 = 3800f;
		}
		foreach (var item3 in list2)
		{
			AddUnique(_fovLoads, item3.Item1);
			AddUnique(_fovSlots, item3.Item2);
			AddUnique(_fovSlots, item3.Item2 + 4);
			_vanillaFov = item3.Item3;
		}
		foreach (var item4 in list3)
		{
			if (Math.Abs(item4.Item3 - num2) < 1f)
			{
				AddUnique(_distLoads, item4.Item1);
			}
			else if (Math.Abs(item4.Item3 - num3) < 1f)
			{
				AddUnique(_maxLoads, item4.Item1);
				AddUnique(_maxSlots, item4.Item2);
				AddUnique(_maxSlots, item4.Item2 + 4);
				_vanillaMax = ((item4.Item3 > 8000f) ? 3800f : item4.Item3);
			}
		}
		string[] array = new string[2] { "ZoomIn@CPlayer", "ZoomOut@CPlayer" };
		foreach (string needle in array)
		{
			long num4 = FindExportRva(needle);
			if (num4 == 0L)
			{
				continue;
			}
			foreach (var item5 in CollectRipMovss(_sharedBase + num4, 256))
			{
				if (Math.Abs(item5.value - num3) < 1f || Math.Abs(item5.value - 3800f) < 1f || Math.Abs(item5.value - 9000f) < 1f)
				{
					AddUnique(_maxLoads, item5.insn);
					AddUnique(_maxSlots, item5.target);
				}
			}
		}
		long num5 = FindExportRva("ResetCamera@CPlayer");
		if (num5 != 0L)
		{
			foreach (var item6 in CollectRipMovss(_sharedBase + num5, 128))
			{
				if (Math.Abs(item6.value - num2) < 1f || Math.Abs(item6.value - 3300f) < 1f || Math.Abs(item6.value - 5600f) < 1f)
				{
					AddUnique(_distLoads, item6.insn);
				}
			}
		}
		if (_fovLoads.Count > 0)
		{
			return _distLoads.Count > 0;
		}
		return false;
	}

	private static void MapPov(float slider, out float fov, out float dist, out float height)
	{
		float num = (slider - 40f) / 27f;
		fov = slider;
		dist = 3300f + num * 2300f;
		height = num * 800f;
	}

	private bool PatchRipFloat(long insnAddr, long plantAddr)
	{
		byte[] array = new byte[8];
		if (!Read(_handle, insnAddr, array) || array[0] != 243 || array[1] != 15 || array[2] != 16)
		{
			return false;
		}
		long num = plantAddr - (insnAddr + 8);
		if (num < int.MinValue || num > int.MaxValue)
		{
			return false;
		}
		_clampPatchAddrs.Add(insnAddr);
		_clampPatchOrig.Add((byte[])array.Clone());
		byte[] array2 = (byte[])array.Clone();
		BitConverter.GetBytes((int)num).CopyTo(array2, 4);
		return ProtectWrite(_handle, insnAddr, array2);
	}

	private static bool WriteIfChanged(nint h, long addr, float value)
	{
		float num = ReadFloat(h, addr);
		if (!float.IsNaN(num) && Math.Abs(num - value) < 0.05f)
		{
			return true;
		}
		return Write(h, addr, BitConverter.GetBytes(value));
	}

	private void WritePlantAndCvars(float fov, float dist)
	{
		if (_handle == IntPtr.Zero || _heightSlotAddr == 0L)
		{
			return;
		}
		WriteIfChanged(_handle, _heightSlotAddr, dist);
		WriteIfChanged(_handle, _heightSlotAddr + 8, 9000f);
		WriteIfChanged(_handle, _heightSlotAddr + 16, fov);
		foreach (long fovSlot in _fovSlots)
		{
			WriteIfChanged(_handle, fovSlot, fov);
		}
		foreach (long maxSlot in _maxSlots)
		{
			WriteIfChanged(_handle, maxSlot, 9000f);
		}
	}

	private static float ReadFloat(nint h, long addr)
	{
		byte[] array = new byte[4];
		if (!Read(h, addr, array))
		{
			return float.NaN;
		}
		return BitConverter.ToSingle(array, 0);
	}

	private void WritePlayerCamSoft(long player, float dist, float height)
	{
		float num = ReadFloat(_handle, player + 300);
		if (float.IsNaN(num) || Math.Abs(num - height) > 8f)
		{
			Write(_handle, player + 300, BitConverter.GetBytes(height));
		}
		float num2 = ReadFloat(_handle, player + 304);
		if (float.IsNaN(num2) || Math.Abs(num2 - dist) > 16f)
		{
			Write(_handle, player + 304, BitConverter.GetBytes(dist));
		}
	}

	private bool IsPlayer(long addr)
	{
		return false;
	}

	private static int IndexOfBytes(byte[] hay, byte[] needle, int start, int hayLen)
	{
		int num = hayLen - needle.Length;
		for (int i = start; i <= num; i++)
		{
			int j;
			for (j = 0; j < needle.Length && hay[i + j] == needle[j]; j++)
			{
			}
			if (j == needle.Length)
			{
				return i;
			}
		}
		return -1;
	}

	private void ScanPlayers()
	{
		_players.Clear();
	}

	private void WriteFreeze()
	{
		if (_handle != IntPtr.Zero && _sharedBase != 0L)
		{
			MapPov(_currentHeight, out var fov, out var dist, out var _);
			WritePlantAndCvars(fov, dist);
		}
	}

	private void RestoreLiveInterpBytes()
	{
		if (_handle == IntPtr.Zero || _sharedBase == 0L || _sharedEnd == 0L)
		{
			return;
		}
		byte[] array = new byte[65536];
		for (long num = _sharedBase; num < _sharedEnd; num += 65520)
		{
			if (!ReadProcessMemory(_handle, (nint)num, array, array.Length, out var r) || r < 16)
			{
				continue;
			}
			for (int i = 0; i <= r - 16; i++)
			{
				if (array[i] == 243 && array[i + 1] == 15 && array[i + 2] == 16 && array[i + 3] == 131 && array[i + 4] == 220 && array[i + 5] == 1 && array[i + 6] == 0 && array[i + 7] == 0 && array[i + 8] == 15 && array[i + 9] == 47 && array[i + 10] == 199)
				{
					if (i >= 2 && array[i - 2] == 144 && array[i - 1] == 144)
					{
						ProtectWrite(_handle, num + i - 2, new byte[2] { 116, 19 });
					}
					if (array[i + 11] == 235)
					{
						ProtectWrite(_handle, num + i + 11, new byte[2]
						{
							118,
							array[i + 12]
						});
					}
					if (array[i + 13] == 144 && array[i + 14] == 144 && array[i + 15] == 144)
					{
						ProtectWrite(_handle, num + i + 13, new byte[4] { 243, 15, 88, 198 });
					}
				}
				if (array[i] == 59 && array[i + 1] == 249 && array[i + 2] == 235 && array[i + 3] == 47 && array[i + 4] == 243 && array[i + 5] == 15 && array[i + 6] == 16 && array[i + 7] == 21)
				{
					ProtectWrite(_handle, num + i + 2, new byte[2] { 116, 47 });
				}
				if (i + 14 <= r)
				{
					bool flag = true;
					for (int j = 0; j < 8; j++)
					{
						if (array[i + j] != 144)
						{
							flag = false;
							break;
						}
					}
					if (flag && array[i + 8] == 137 && array[i + 9] == 187 && array[i + 10] == 212 && array[i + 11] == 1)
					{
						ProtectWrite(_handle, num + i, new byte[8] { 243, 15, 17, 131, 216, 1, 0, 0 });
					}
				}
				if (array[i] == 15 && array[i + 1] == 47 && array[i + 2] == 199 && array[i + 3] == 235 && array[i + 4] == 18 && array[i + 5] == 144 && array[i + 6] == 144 && array[i + 7] == 144 && array[i + 8] == 144 && array[i + 9] == 235 && array[i + 10] == 12 && array[i + 11] == 72 && array[i + 12] == 139 && array[i + 13] == 3)
				{
					ProtectWrite(_handle, num + i + 3, new byte[2] { 118, 18 });
					ProtectWrite(_handle, num + i + 5, new byte[4] { 243, 15, 88, 198 });
				}
			}
		}
	}

	private void TryPatch(long addr, byte[] patch)
	{
		byte[] array = new byte[patch.Length];
		if (!Read(_handle, addr, array))
		{
			return;
		}
		bool flag = true;
		for (int i = 0; i < patch.Length; i++)
		{
			if (array[i] != patch[i])
			{
				flag = false;
				break;
			}
		}
		if (!flag && ProtectWrite(_handle, addr, patch))
		{
			_clampPatchAddrs.Add(addr);
			_clampPatchOrig.Add(array);
		}
	}

	private void RestoreClampPatches()
	{
		if (_handle == IntPtr.Zero)
		{
			_clampPatchAddrs.Clear();
			_clampPatchOrig.Clear();
			return;
		}
		for (int i = 0; i < _clampPatchAddrs.Count; i++)
		{
			ProtectWrite(_handle, _clampPatchAddrs[i], _clampPatchOrig[i]);
		}
		_clampPatchAddrs.Clear();
		_clampPatchOrig.Clear();
	}

	public float? ReadLiveHeight()
	{
		if (_handle == IntPtr.Zero || _heightSlotAddr == 0L)
		{
			return _currentHeight;
		}
		byte[] array = new byte[4];
		if (Read(_handle, _heightSlotAddr + 16, array))
		{
			return BitConverter.ToSingle(array, 0);
		}
		return _currentHeight;
	}

	public MaintainStatus TickMaintain()
	{
		try
		{
			if (!_active || _handle == IntPtr.Zero)
			{
				return MaintainStatus.Ok;
			}
			_maintainTicks++;
			WriteFreeze();
			if ((_maintainTicks & 0x3F) != 0)
			{
				return MaintainStatus.Ok;
			}
			if (!IsGameAlive())
			{
				return MaintainStatus.MapLoading;
			}
			return MaintainStatus.Ok;
		}
		catch
		{
			return MaintainStatus.MapLoading;
		}
	}

	public string? Enable(float height)
	{
		RestoreAndCleanup();
		return InstallHooks(height);
	}

	public string? TryReapply(float height)
	{
		_driftTicks = 0;
		_mapStableTicks = 0;
		ReleaseOurMemoryOnly();
		return InstallHooks(height);
	}

	private string? InstallHooks(float height)
	{
		Process process = FindGame();
		if (process == null)
		{
			return "heroesofnewerth.exe not running — เปิดเกมก่อน";
		}
		string bitnessMismatchMessage = GetBitnessMismatchMessage(process);
		if (bitnessMismatchMessage != null)
		{
			return bitnessMismatchMessage;
		}
		if (!TryGetSharedModule(process, out var sharedBase, out var sharedEnd))
		{
			return "shared.dll not loaded — เข\u0e49าแมพก\u0e48อน";
		}
		_handle = OpenProcess(2035711u, inherit: false, process.Id);
		if (_handle == IntPtr.Zero)
		{
			return "OpenProcess failed — run as Admin";
		}
		_sharedBase = sharedBase;
		_sharedEnd = sharedEnd;
		_pid = process.Id;
		_currentHeight = height;
		_maintainTicks = 0;
		_driftTicks = 0;
		_mapStableTicks = 0;
		_players.Clear();
		_plantInModule = false;
		if (!TryResolveCamLayout())
		{
			ReleaseOurMemoryOnly();
			return "SetupCamera not found — เข\u0e49าแมพก\u0e48อน";
		}
		_heightSlotAddr = AllocCaveNearHook(_handle, _setupCamAddr);
		if (_heightSlotAddr == 0L || !FitsRel32(_setupCamAddr, _heightSlotAddr))
		{
			_heightSlotAddr = _sharedBase + 12682240;
			_plantInModule = true;
			if (!FitsRel32(_setupCamAddr, _heightSlotAddr))
			{
				_heightSlotAddr = 0L;
				ReleaseOurMemoryOnly();
				return "cam plant alloc failed";
			}
		}
		MapPov(height, out var fov, out var dist, out var height2);
		WritePlantAndCvars(fov, dist);
		int num = 0;
		foreach (long fovLoad in _fovLoads)
		{
			if (PatchRipFloat(fovLoad, _heightSlotAddr + 16))
			{
				num++;
			}
		}
		foreach (long maxLoad in _maxLoads)
		{
			if (PatchRipFloat(maxLoad, _heightSlotAddr + 8))
			{
				num++;
			}
		}
		foreach (long distLoad in _distLoads)
		{
			if (PatchRipFloat(distLoad, _heightSlotAddr))
			{
				num++;
			}
		}
		if (num == 0)
		{
			ReleaseOurMemoryOnly();
			return "SetupCamera loads not found — เข\u0e49าแมพก\u0e48อน";
		}
		WriteFreeze();
		_active = true;
		try
		{
			File.WriteAllText(Path.Combine(Path.GetTempPath(), "camheight_debug.txt"), $"liveCam patches={num} fovSites={_fovLoads.Count} distSites={_distLoads.Count} maxSites={_maxLoads.Count} setup={_setupCamAddr - _sharedBase:X} plant={_heightSlotAddr:X} fov={fov} dist={dist} h={height2}");
		}
		catch
		{
		}
		return null;
	}

	public string? SetHeight(float height)
	{
		if (!_active || _handle == IntPtr.Zero)
		{
			return "Not active";
		}
		_currentHeight = height;
		_driftTicks = 0;
		WriteFreeze();
		return null;
	}

	public void Disable()
	{
		RestoreAndCleanup();
	}

	private void RestoreAndCleanup()
	{
		if (_handle != IntPtr.Zero && _sharedBase != 0L)
		{
			foreach (long fovSlot in _fovSlots)
			{
				Write(_handle, fovSlot, BitConverter.GetBytes(_vanillaFov));
			}
			foreach (long maxSlot in _maxSlots)
			{
				Write(_handle, maxSlot, BitConverter.GetBytes(_vanillaMax));
			}
		}
		RestoreClampPatches();
		if (_handle != IntPtr.Zero)
		{
			foreach (HookSite hook in _hooks)
			{
				try
				{
					byte[] array = new byte[8];
					if (Read(_handle, hook.HookAddr, array) && IsHooked(array))
					{
						ProtectWrite(_handle, hook.HookAddr, hook.OrigBytes);
					}
				}
				catch
				{
				}
			}
		}
		ReleaseOurMemoryOnly();
	}

	private void ReleaseOurMemoryOnly()
	{
		if (_handle != IntPtr.Zero)
		{
			foreach (HookSite hook in _hooks)
			{
				if (hook.CaveAddr != 0L)
				{
					VirtualFreeEx(_handle, (nint)hook.CaveAddr, UIntPtr.Zero, 32768u);
				}
			}
			if (_heightSlotAddr != 0L && !_plantInModule)
			{
				VirtualFreeEx(_handle, (nint)_heightSlotAddr, UIntPtr.Zero, 32768u);
			}
			CloseHandle(_handle);
		}
		_handle = IntPtr.Zero;
		_heightSlotAddr = 0L;
		_plantInModule = false;
		_sharedBase = 0L;
		_sharedEnd = 0L;
		_heightFieldAddrs.Clear();
		_hooks.Clear();
		_clampPatchAddrs.Clear();
		_clampPatchOrig.Clear();
		_players.Clear();
		_fovLoads.Clear();
		_maxLoads.Clear();
		_distLoads.Clear();
		_fovSlots.Clear();
		_maxSlots.Clear();
		_setupCamAddr = 0L;
		_maintainTicks = 0;
		_driftTicks = 0;
		_mapStableTicks = 0;
	}

	public void Dispose()
	{
		Disable();
	}
}
