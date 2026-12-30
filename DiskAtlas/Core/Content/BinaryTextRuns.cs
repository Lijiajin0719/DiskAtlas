using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Content;

internal static class BinaryTextRuns
{
	private sealed class Run(BoundedPlain.Prefix output, bool wide, long outputLength, int limit)
	{
		private readonly char[] head = new char[8];

		private readonly int min = (wide ? 6 : 8);

		private int length;

		private int first;

		private int last;

		private BoundedPlain.Prefix.Mark start;

		private BoundedPlain.Prefix.Mark tail;

		internal long OutputLength = outputLength;

		internal bool Next(char c)
		{
			bool num;
			if (!wide)
			{
				if (c < ' ')
				{
					goto IL_0022;
				}
				num = c <= '~';
			}
			else
			{
				num = WideChar(c);
			}
			if (num)
			{
				if (length < min)
				{
					head[length] = c;
				}
				length++;
				if (length == min)
				{
					start = output.Save();
					first = -1;
					last = -1;
					for (int i = 0; i < min; i++)
					{
						Put(head[i], i);
					}
				}
				else if (length > min)
				{
					Put(c, length - 1);
				}
				return false;
			}
			goto IL_0022;
			IL_0022:
			return End();
		}

		private void Put(char c, int index)
		{
			if (!wide)
			{
				output.Printable(c);
				return;
			}
			bool flag = char.IsWhiteSpace(c);
			if (first < 0)
			{
				if (flag)
				{
					return;
				}
				first = index;
			}
			if (flag && last == index - 1)
			{
				tail = output.Save();
			}
			output.Printable(c);
			if (!flag)
			{
				last = index;
			}
		}

		internal bool End()
		{
			if (length < min)
			{
				length = 0;
				return false;
			}
			int num = (wide ? (last - first + 1) : length);
			if (wide && (first < 0 || num < 4))
			{
				output.ResetTo(start);
			}
			else
			{
				if (wide && last != length - 1)
				{
					output.ResetTo(tail);
				}
				output.Feed("\r\n");
				OutputLength += num + 2;
			}
			length = 0;
			return OutputLength > limit;
		}

		private static bool WideChar(char c)
		{
			if (c >= 'a')
			{
				if (c >= '一')
				{
					if (c >= '\uff00')
					{
						if (c <= '\uffef')
						{
							goto IL_008e;
						}
					}
					else if (c <= '鿿')
					{
						goto IL_008e;
					}
				}
				else if (c >= '\u3000')
				{
					if (c <= '〿')
					{
						goto IL_008e;
					}
				}
				else if (c <= 'z')
				{
					goto IL_008e;
				}
				goto IL_0092;
			}
			switch (c)
			{
			case ' ':
			case '\'':
			case '(':
			case ')':
			case ',':
			case '-':
			case '.':
			case '/':
			case '0':
			case '1':
			case '2':
			case '3':
			case '4':
			case '5':
			case '6':
			case '7':
			case '8':
			case '9':
			case 'A':
			case 'B':
			case 'C':
			case 'D':
			case 'E':
			case 'F':
			case 'G':
			case 'H':
			case 'I':
			case 'J':
			case 'K':
			case 'L':
			case 'M':
			case 'N':
			case 'O':
			case 'P':
			case 'Q':
			case 'R':
			case 'S':
			case 'T':
			case 'U':
			case 'V':
			case 'W':
			case 'X':
			case 'Y':
			case 'Z':
				break;
			default:
				goto IL_0092;
			}
			goto IL_008e;
			IL_0092:
			return false;
			IL_008e:
			return true;
		}
	}

	private const int Block = 32768;

	internal static string Read(Stream source, long length, int limit, CancellationToken token)
	{
		BoundedPlain.Prefix prefix = new BoundedPlain.Prefix(limit);
		byte[] array = ArrayPool<byte>.Shared.Rent(32768);
		long outputLength = 0L;
		try
		{
			for (int i = 0; i < 2; i++)
			{
				source.Position = 0L;
				long num = length;
				bool flag = i == 0;
				Run run = new Run(prefix, flag, outputLength, limit);
				int num2 = -1;
				while (num > 0)
				{
					token.ThrowIfCancellationRequested();
					if (token.CanBeCanceled)
					{
						IndexDiskSpace.CheckPauseSignal();
					}
					int num3 = source.Read(array, 0, (int)Math.Min(num, 32768L));
					if (num3 == 0)
					{
						break;
					}
					num -= num3;
					bool flag2 = false;
					if (flag)
					{
						int num4 = 0;
						if (num2 >= 0)
						{
							flag2 = run.Next((char)(num2 | (array[num4++] << 8)));
							num2 = -1;
						}
						while (!flag2 && num4 + 1 < num3)
						{
							flag2 = run.Next((char)(array[num4] | (array[num4 + 1] << 8)));
							num4 += 2;
						}
						if (num4 < num3)
						{
							num2 = array[num4];
						}
					}
					else
					{
						int num5 = 0;
						while (!flag2 && num5 < num3)
						{
							flag2 = run.Next((char)array[num5]);
							num5++;
						}
					}
					if (flag2)
					{
						break;
					}
				}
				run.End();
				outputLength = run.OutputLength;
			}
			return prefix.Finish((StringBuilder b, int n) => b.ToString(0, n));
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(array, clearArray: true);
		}
	}
}
