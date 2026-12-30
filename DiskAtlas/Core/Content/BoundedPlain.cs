using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Content;

internal static class BoundedPlain
{
	internal sealed class Prefix(int maximum)
	{
		internal readonly record struct Mark(int Count, long Length, long Last, bool Cr, int Lines);

		private StringBuilder _prefix = new StringBuilder(Math.Min(maximum, 4096));

		private long _length;

		private long _lastNonWhitespace;

		private bool _cr;

		private int _lines;

		internal bool PrefixComplete => _lastNonWhitespace > maximum;

		internal Mark Save()
		{
			return new Mark(_prefix.Length, _length, _lastNonWhitespace, _cr, _lines);
		}

		internal void ResetTo(Mark m)
		{
			_prefix.Length = m.Count;
			_length = m.Length;
			_lastNonWhitespace = m.Last;
			_cr = m.Cr;
			_lines = m.Lines;
		}

		internal void Printable(char c)
		{
			_cr = false;
			_lines = 0;
			Add(c);
		}

		internal void Reset()
		{
			_prefix = new StringBuilder(Math.Min(maximum, 4096));
			_length = (_lastNonWhitespace = 0L);
			_cr = false;
			_lines = 0;
		}

		internal void Feed(ReadOnlySpan<char> input)
		{
			int i = 0;
			while (i < input.Length)
			{
				if (_cr)
				{
					_cr = false;
					if (input[i] == '\n')
					{
						i++;
						continue;
					}
				}
				int num = i;
				for (; i < input.Length && input[i] >= ' ' && input[i] != '\u007f'; i++)
				{
				}
				if (i > num)
				{
					_lines = 0;
					int num2 = num;
					Add(input.Slice(num2, i - num2));
					continue;
				}
				char c = input[i++];
				if (c == '\r')
				{
					_cr = true;
					c = '\n';
				}
				bool flag;
				switch (c)
				{
				case '\n':
					if (_lines < 2)
					{
						Add('\n');
						_lines++;
					}
					continue;
				case '\t':
				case '\f':
					flag = true;
					break;
				default:
					flag = false;
					break;
				}
				if (flag)
				{
					_lines = 0;
					Add(c);
				}
			}
		}

		private void Add(char c)
		{
			if (_length != 0L || !char.IsWhiteSpace(c))
			{
				if (_length < maximum)
				{
					_prefix.Append(c);
				}
				_length++;
				if (!char.IsWhiteSpace(c))
				{
					_lastNonWhitespace = _length;
				}
			}
		}

		private void Add(ReadOnlySpan<char> span)
		{
			if (_length == 0L)
			{
				span = span.TrimStart();
			}
			if (!span.IsEmpty)
			{
				int num = (int)Math.Min(span.Length, Math.Max(0L, maximum - _length));
				if (num != 0)
				{
					_prefix.Append(span.Slice(0, num));
				}
				int length = span.TrimEnd().Length;
				if (length != 0)
				{
					_lastNonWhitespace = _length + length;
				}
				_length += span.Length;
			}
		}

		internal T Finish<T>(Func<StringBuilder, int, T> consume)
		{
			int num = (int)Math.Min(maximum, _lastNonWhitespace);
			if (num > 0 && _lastNonWhitespace > maximum && char.IsHighSurrogate(_prefix[num - 1]))
			{
				num--;
			}
			return consume(_prefix, num);
		}
	}

	internal const int SwitchBytes = 262144;

	private const int Block = 32768;

	private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

	private static readonly UTF8Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

	internal static string Read(Stream stream, long length, int limit, CancellationToken token)
	{
		return Read(stream, length, limit, token, (StringBuilder b, int n) => b.ToString(0, n));
	}

	internal static T Read<T>(Stream stream, long length, int limit, CancellationToken token, Func<StringBuilder, int, T> consume)
	{
		byte[] bytes = ArrayPool<byte>.Shared.Rent(32768);
		char[] chars = ArrayPool<char>.Shared.Rent(32770);
		try
		{
			Span<byte> buffer = stackalloc byte[(int)Math.Min(length, 4096L)];
			stream.Position = 0L;
			int num = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
			Span<byte> span = buffer.Slice(0, num);
			Prefix sink = new Prefix(limit);
			Encoding encoding = StrictUtf8;
			int skip = 0;
			bool flag = false;
			if (span.StartsWith("\ufeff"u8))
			{
				encoding = Utf8;
				skip = 3;
			}
			else if (span.StartsWith(new byte[2] { 255, 254 }))
			{
				encoding = Encoding.Unicode;
				skip = 2;
				flag = true;
			}
			else if (span.StartsWith(new byte[2] { 254, 255 }))
			{
				encoding = Encoding.BigEndianUnicode;
				skip = 2;
				flag = true;
			}
			else if (num >= 4 && span.Contains((byte)0))
			{
				int num2 = 0;
				int num3 = 0;
				for (int i = 0; i < num; i++)
				{
					if (span[i] == 0)
					{
						if ((i & 1) == 0)
						{
							num2++;
						}
						else
						{
							num3++;
						}
					}
				}
				if (num3 > num / 8 && num2 < num / 16)
				{
					encoding = Encoding.Unicode;
				}
				else if (num2 > num / 8 && num3 < num / 16)
				{
					encoding = Encoding.BigEndianUnicode;
				}
			}
			try
			{
				Decode(encoding, flag ? ((length - skip) & -2) : (length - skip));
			}
			catch (DecoderFallbackException) when (encoding == StrictUtf8)
			{
				Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
				Encoding encoding2 = Encoding.GetEncoding(54936);
				stream.Position = 0L;
				int num4 = (int)Math.Min(8004L, length);
				int length2 = stream.ReadAtLeast(bytes.AsSpan(0, num4), num4, throwOnEndOfStream: false);
				int chars2 = encoding2.GetChars(bytes.AsSpan(0, length2), chars);
				Encoding selected = ((chars.AsSpan(0, Math.Min(2000, chars2)).IndexOfAnyInRange('一', '鿿') >= 0) ? encoding2 : Encoding.GetEncoding(1252));
				sink.Reset();
				Decode(selected, length);
			}
			return sink.Finish(consume);
			void Decode(Encoding encoding3, long count)
			{
				stream.Position = skip;
				Decoder decoder = encoding3.GetDecoder();
				long num5 = count;
				bool flag2 = false;
				while (!flag2)
				{
					token.ThrowIfCancellationRequested();
					if (token.CanBeCanceled)
					{
						IndexDiskSpace.CheckPauseSignal();
					}
					int num6 = ((num5 != 0L) ? stream.Read(bytes, 0, (int)Math.Min(32768L, num5)) : 0);
					num5 -= num6;
					bool flag3 = num5 == 0L || num6 == 0;
					int num7 = 0;
					bool completed;
					do
					{
						decoder.Convert(bytes.AsSpan(num7, num6 - num7), chars, flag3, out var bytesUsed, out var charsUsed, out completed);
						if (!sink.PrefixComplete)
						{
							sink.Feed(chars.AsSpan(0, charsUsed));
						}
						num7 += bytesUsed;
					}
					while (!completed);
					flag2 = flag3;
				}
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
			ArrayPool<char>.Shared.Return(chars, clearArray: true);
		}
	}
}
