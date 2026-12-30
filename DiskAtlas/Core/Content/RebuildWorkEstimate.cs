using System;

namespace DiskAtlas.Core.Content;

internal sealed class RebuildWorkEstimate
{
	private struct Bucket
	{
		internal long Left;

		internal long Seen;

		internal double LeftWork;

		internal double SeenWork;

		internal double Seconds;

		internal double Mean;

		internal double M2;

		internal double Predicted;

		internal double RemainingSeconds => Predicted * (LeftWork / Math.Max(LeftWork + SeenWork, 1.0));
	}

	private const int Bands = 7;

	private const double MiB = 1048576.0;

	private readonly Bucket[] _buckets = new Bucket[42];

	private readonly double[] _ratios = new double[8];

	private int _windows;

	private int _slot;

	private double _stamp;

	private double _serial;

	private bool _invalid;

	internal long Images { get; private set; }

	internal static int Group(string ext)
	{
		if (!ContentFormats.ImageExts.Contains(ext))
		{
			if (!ContentFormats.PlainExts.Contains(ext))
			{
				if (!ContentFormats.OfficeExts.Contains(ext))
				{
					if (!(ext == "pdf"))
					{
						if (!ContentFormats.ArchiveExts.Contains(ext))
						{
							return 5;
						}
						return 4;
					}
					return 3;
				}
				return 2;
			}
			return 1;
		}
		return 0;
	}

	private static int Cell(int kind, long bytes)
	{
		int num = kind * 7;
		int num2;
		if (kind == 0)
		{
			num2 = 0;
		}
		else
		{
			int num3 = ((bytes < 524288) ? ((bytes >= 4096) ? ((bytes < 65536) ? 1 : 2) : 0) : ((bytes < 33554432) ? ((bytes >= 4194304) ? 4 : 3) : ((bytes >= 268435456) ? 6 : 5)));
			num2 = num3;
		}
		return num + num2;
	}

	private static double Units(int kind, long size)
	{
		if (kind != 0)
		{
			return 1.0 + (double)Math.Max(0L, size) / 65536.0;
		}
		return 1.0;
	}

	private static double Prior(int kind, long bytes)
	{
		return kind switch
		{
			0 => 0.00045, 
			1 => 0.00075 + (double)Math.Min(bytes, 80000004L) / 39845888.0, 
			2 => 0.016 + Math.Min(bytes, 67108864.0) / 13631488.0, 
			3 => 0.032 + Math.Min(bytes, 134217728.0) / 10485760.0, 
			4 => 0.008 + Math.Min(bytes, 134217728.0) / 9437184.0, 
			_ => 0.0014 + (double)Math.Min(bytes, 80000004L) / 25165824.0, 
		};
	}

	internal (double Seconds, bool Calibrating) Numeric()
	{
		double num = 0.65;
		if (_windows > 0)
		{
			Span<double> destination = stackalloc double[8];
			_ratios.AsSpan(0, _windows).CopyTo(destination);
			destination.Slice(0, _windows).Sort();
			num = Math.Clamp(destination[_windows / 2], 0.13, 4.0);
		}
		double num2 = 0.0;
		double num3 = 0.0;
		Span<Bucket> span = _buckets.AsSpan();
		for (int i = 0; i < span.Length; i++)
		{
			ref Bucket reference = ref span[i];
			if (reference.Left != 0L)
			{
				Bucket bucket = reference;
				double remainingSeconds = bucket.RemainingSeconds;
				double num4 = ((reference.SeenWork > 0.0) ? (reference.Seconds * (reference.LeftWork / reference.SeenWork)) : remainingSeconds);
				double num5 = (double)reference.Seen / ((double)reference.Seen + 6.0);
				double num6 = remainingSeconds * (1.0 - num5) + num4 * num5;
				num2 += num6;
				if (reference.Seen < 6)
				{
					num3 += num6;
				}
			}
		}
		return (Seconds: num2 * num, Calibrating: _invalid || _windows < 3 || num3 > num2 * 0.15);
	}

	internal void Plan(int kind, long bytes)
	{
		ref Bucket reference = ref _buckets[Cell(kind, bytes)];
		reference.Left++;
		reference.LeftWork += Units(kind, bytes);
		reference.Predicted += Prior(kind, bytes);
		if (kind == 0)
		{
			Images++;
		}
	}

	internal void Commit(int kind, long bytes, double serviceSeconds)
	{
		if (kind < 0)
		{
			_invalid = true;
			return;
		}
		ref Bucket reference = ref _buckets[Cell(kind, bytes)];
		if (reference.Left <= 0)
		{
			_invalid = true;
			return;
		}
		double num = Units(kind, bytes);
		reference.Left--;
		reference.LeftWork -= num;
		reference.Seen++;
		reference.SeenWork += num;
		reference.Seconds += serviceSeconds;
		double num2 = serviceSeconds / num;
		double num3 = num2 - reference.Mean;
		reference.Mean += num3 / (double)reference.Seen;
		reference.M2 += num3 * (num2 - reference.Mean);
		_serial += serviceSeconds;
	}

	internal void Tick(double wallSeconds)
	{
		double num = wallSeconds - _stamp;
		if (!(num < 1.0) && !(_serial <= 0.0))
		{
			_ratios[_slot] = num / _serial;
			_slot = (_slot + 1) % _ratios.Length;
			_windows = Math.Min(_windows + 1, _ratios.Length);
			_stamp = wallSeconds;
			_serial = 0.0;
		}
	}

	internal (double Low, double High)? Range()
	{
		if (_invalid || _windows < 3)
		{
			return null;
		}
		double num = 0.0;
		double num2 = 0.0;
		Bucket[] buckets = _buckets;
		for (int i = 0; i < buckets.Length; i++)
		{
			Bucket bucket = buckets[i];
			if (bucket.Left != 0L)
			{
				if (bucket.Seen < 6 || bucket.Seconds <= 0.0)
				{
					return null;
				}
				double num3 = bucket.Seconds / bucket.SeenWork;
				double num4 = Math.Sqrt(Math.Max(0.0, bucket.M2) / (double)(bucket.Seen - 1)) / Math.Max(bucket.Mean, 1E-12);
				double num5 = Math.Max(0.2, 2.0 * num4 * Math.Sqrt(1.0 / (double)bucket.Seen + 1.0 / (double)bucket.Left));
				if (!double.IsFinite(num5) || num5 > 1.5)
				{
					return null;
				}
				double num6 = num3 * Math.Max(0.0, bucket.LeftWork);
				num += num6 / (1.0 + num5);
				num2 += num6 * (1.0 + num5);
			}
		}
		double num7 = double.MaxValue;
		double num8 = 0.0;
		for (int j = 0; j < _windows; j++)
		{
			num7 = Math.Min(num7, _ratios[j]);
			num8 = Math.Max(num8, _ratios[j]);
		}
		if (num7 <= 0.0 || num8 / num7 > 4.0 || num2 <= 0.0)
		{
			return null;
		}
		num *= num7;
		num2 *= num8;
		if (!double.IsFinite(num2) || !(num2 <= 31536000.0) || !(num2 / Math.Max(0.001, num) <= 5.0))
		{
			return null;
		}
		return (num, num2);
	}
}
