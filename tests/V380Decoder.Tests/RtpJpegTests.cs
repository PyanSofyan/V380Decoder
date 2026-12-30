using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtpJpegTests
{
    // Synthetic 64x48 RGB gradient encoded by Pillow/libjpeg with standard
    // Huffman tables, subsampling 4:2:2 / 4:2:0 and restart interval 1.
    internal static byte[] Fixture(int type = 0) => Convert.FromBase64String(type switch
    {
        0 =>
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAx" +
            "NDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIy" +
            "MjIyMjIyMjL/wAARCAAwAEADASEAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUF" +
            "BAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVW" +
            "V1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi" +
            "4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAEC" +
            "AxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVm" +
            "Z2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq" +
            "8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDlNM8E9P3X6V2WmeCfu/uv0pYTGHXkGdbanOQeEPKiCqmHb07CtVfBP/Eruv3X/LF+3+ya" +
            "vPc39rj40k9IJL5vV/ovkGR5xbDSd+j/ACM/TPBP3f3X6Vqa54Q2aBPEsXLBc8dtwr0MZmzw2ElNPV2S+bt+C1Iy/OL4Spr9mX5M" +
            "x9M8E9P3X6Vrax4J/wCJXD+6/wCWw7f7LVx5XjP30SoZ1/wnVNehiaZpmucf8TTUf/Al/wDGuw0/TtbjTe2q6jgDP/Hy/wDjXZRq" +
            "YSlB1JQjZK+y6GXD+JwjaXs4/wDgK/yONsbDXppN7arqPPQfaX4H510y6Zrn9l3X/E01H/Uv/wAvL/3T714tGtQr4h1ZwjeTvsu/" +
            "oaZTiMGsPJezjs/srt6GZY2GtQx721XUOOg+0vyfzqfUdO12TRrl21XUckqf+Pl/7w967M/xWFdejhlCOjUnovRfr/W85ZXwf1Gt" +
            "L2cfgl9ldn5FfTNM1z5f+JpqP/gS/wDjWjr9jrcOjRMdU1HPnAD/AEl+u1veu/D4jC4aLrOnH3VfZEUsRhHl9Rezjt/Kv8jJ0y68" +
            "Ucf6f/5Lxf8AxNdFFqXihmES3/A+9/o8XJ/75rnzxYLD4BxUdZ+7u9t317K3zJ4aoZc5L3Pxl/mcxpl14o+X/T//ACXi/wDia6pb" +
            "rxR/Zd1/p3/LF/8Al3i/un/ZqMDg8FzL3Pxf+Y8qpZd7CXudH1l29Tm4NS8TyyKi3+UXuLePk/8AfNa17deKP7Dn/wBO/u/8u8X9" +
            "4f7NedXWCxeZOqo6cyS1lstF167/ADLwFDL45fUXJ9iXWXZ+ZBpl14o4/wBO/wDJeL/4mjxFqPieaxhIv/kEwA/0aP8Aut/s16Gd" +
            "RwVOlToqOs5d5bL597EYWjl7wFV8nTvL/Mp2viTXIIgRYaduPC/un/P79bmma9rny/6Bp3/fp/8A4uuXiTC4WpioUFKXuLut38u1" +
            "ieGcvwainzy+9f5GLpmva5x/oGnf9+n/APi66C78S65Fo10q2OnB2hfpE+QNp5+/XoYnDYbC4SdVTknay1W70XT5k5Nl+DlSa55b" +
            "Pqu3oc3pmva58v8AoGnf9+n/APi66C917XP7Dn/0DTv4f+WT/wB4f7debl2WYb2sPeluuq/yLwmBwf1Gr78vgl1XZ+RmReJNcRFi" +
            "Ww07LDn91JwP++6l1jXtc/suH/QNO/1w/wCWT/3W/wBupzPC4atmqhzStCy3Xq+nd2+QYbL8Gssqe/Lbuv8AIyLPxUZpdx8P8dB/" +
            "pPb/AL4rrtM8S9P+Kf8A/Jr/AOwrmeBeJxE6zq/E7/D/AMEnh7LLKK9v/wCS/wD2xiaf4oEab28P8AZ/4+v/ALCtGTxS02n3bt4f" +
            "6wvgfaugwf8AYrv4iwlvZYZVd3zPT5Lr6/1tORZZ+4m/b9H9ny/xGXpniX7v/FP/APk1/wDYVu6n4pWHw9cO3h/ptwPtXU7h/sV2" +
            "YbARoL2s6ukddv8Agk4PLL4Kqvb/AGZfZ8n/AHjA0/xQZH3t4f5Jz/x9f/YVqav4l/4lcP8AxT//AC2H/L1/st/sV42Ay2VXEqpK" +
            "rq3fbv8AM0p5bbLqi9v0/l/+2MTTNe0P5f8AQNR/79J/8XXZaZr2h8f6BqP/AH6T/wCLrrwmWYn+aP3v/IyyDA4zT34/e/8AI5WL" +
            "xLobMIlsNRwPvfu05P8A33W6uvaH/Zd1/oGo/wCpf/lkn90/7dcmYYfFYrMpSU42T5Vq9lp26u7+Y8ly/GRwz9+Oz6vt6GdpmvaH" +
            "x/oGo/8AfpP/AIurmteJdDl0adFsNQKLt5EacncP9uvQznD4mjhoUlON5yS3eyd309F8ycty/GPB1Xzx0hLq+z8jP0zXtD+X/QNR" +
            "/wC/Sf8Axda2r69of9lw/wCgaj/rh/yyT+63+3V5XlmJ9tH3o/e/8hQwOM/s6p78du7/AMj/2Q==",
        1 =>
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAx" +
            "NDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIy" +
            "MjIyMjIyMjL/wAARCAAwAEADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUF" +
            "BAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVW" +
            "V1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi" +
            "4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAEC" +
            "AxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVm" +
            "Z2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq" +
            "8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDlNM8E9P3X6V2WmeCfu/uv0rmNM0zXOP8Aiaaj/wCBL/412Gn6drcab21XUcAZ/wCPl/8A" +
            "GujD0ZwjzSqpJHRkGKrafvl+JycHhDyogqph29OwrVXwT/xK7r91/wAsX7f7JrEsbDXppN7arqPPQfaX4H510y6Zrn9l3X/E01H/" +
            "AFL/APLy/wDdPvXJjMVWzDGKaqLlWkd9u/q/62KyavWhh5L2y2ffsYmmeCfu/uv0rU1zwhs0CeJYuWC547bhVOxsNahj3tquocdB" +
            "9pfk/nU+o6drsmjXLtquo5JU/wDHy/8AeHvXdmuNqYaMcNTqrnna/kr/AK7feRl1es8FVbrL4Jd+zMzTPBPT91+la2seCf8AiVw/" +
            "uv8AlsO3+y1VNM0zXPl/4mmo/wDgS/8AjWjr9jrcOjRMdU1HPnAD/SX67W96rAwlRkqlSqklqwp4ms8vqJVlt5mTpl14o4/0/wD8" +
            "l4v/AImuii1LxQzCJb/gfe/0eLk/981g2viTXIIgRYaduPC/un/P79bmma9rny/6Bp3/AH6f/wCLrm4gqypwWCpQjd/Ftt0W3Xr5" +
            "eplwzTk7SdOH4f5HNaZdeKPl/wBP/wDJeL/4muqW68Uf2Xdf6d/yxf8A5d4v7p/2awNM17XOP9A07/v0/wD8XXQXfiXXItGulWx0" +
            "4O0L9InyBtPP362jRjhKbr1KcLL0+75iyiM5UZJU4bPt29DmoNS8TyyKi3+UXuLePk/981rXt14o/sOf/Tv7v/LvF/eH+zWVpmva" +
            "58v+gad/36f/AOLroL3Xtc/sOf8A0DTv4f8Alk/94f7dedSpVsXi1XqU4XbXb7tuheCjKOAqpU4fBLt2fkZumXXijj/Tv/JeL/4m" +
            "jxFqPieaxhIv/kEwA/0aP+63+zSReJNcRFiWw07LDn91JwP++6l1jXtc/suH/QNO/wBcP+WT/wB1v9ut83qSniIYKnCFk7y236Lb" +
            "pu/P0JwtOX9nVJOnDby/yMiz8VGaXcfD/HQf6T2/74rrtM8S9P8Ain//ACa/+wrmNM17Q/l/0DUf+/Sf/F12Wma9ofH+gaj/AN+k" +
            "/wDi65qWDdao6lSk23q9X/mZcP04JJKg/vf+ZzOn+KBGm9vD/AGf+Pr/AOwrRk8UtNp927eH+sL4H2roMH/YrKi8S6GzCJbDUcD7" +
            "37tOT/33W6uvaH/Zd1/oGo/6l/8Alkn90/7dPOZxxOJjhqdJ8kHrq9Zff02+8MkoxWHk3Qez6vt6mHpniX7v/FP/APk1/wDYVu6n" +
            "4pWHw9cO3h/ptwPtXU7h/sVm6Zr2h8f6BqP/AH6T/wCLq5rXiXQ5dGnRbDUCi7eRGnJ3D/brvxHJl9JVFSfM2lFXe/39P+B1JwFG" +
            "M8HVXsH8Eur7PzMbT/FBkfe3h/knP/H1/wDYVqav4l/4lcP/ABT/APy2H/L1/st/sVU0zXtD+X/QNR/79J/8XWtq+vaH/ZcP+gaj" +
            "/rh/yyT+63+3XHluX89eMpUm233f+ZUIQ/s6p+4e3d/5n//Z",
        64 =>
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAx" +
            "NDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIy" +
            "MjIyMjIyMjL/wAARCAAwAEADASEAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUF" +
            "BAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVW" +
            "V1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi" +
            "4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAEC" +
            "AxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVm" +
            "Z2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq" +
            "8vP09fb3+Pn6/90ABAAB/9oADAMBAAIRAxEAPwDlNM8E9P3X6V2WmeCfu/uv0pYTGHXkGdban//Qw4PCHlRBVTDt6dhWqvgn/iV3" +
            "X7r/AJYv2/2TVZ7m/tcfGknpBJfN6v8ARfI68jzi2Gk79H+R/9HI0zwT9391+lamueENmgTxLFywXPHbcK9LGZs8NhJTT1dkvm7f" +
            "gtToy/OL4Spr9mX5M//SxNM8E9P3X6Vrax4J/wCJXD+6/wCWw7f7LVtleM/fROqGdf8ACdU16H//0+f0zTNc4/4mmo/+BL/412Gn" +
            "6drcab21XUcAZ/4+X/xr0qNTCUoOpKEbJX2XQ14fxOEbS9nH/wABX+R//9TnbGw16aTe2q6jz0H2l+B+ddMuma5/Zd1/xNNR/wBS" +
            "/wDy8v8A3T71z0a1CviHVnCN5O+y7+h05TiMGsPJezjs/srt6H//1aFjYa1DHvbVdQ46D7S/J/Op9R07XZNGuXbVdRySp/4+X/vD" +
            "3rTP8VhXXo4ZQjo1J6L0X6/1vvllfB/Ua0vZx+CX2V2fkf/Wz9M0zXPl/wCJpqP/AIEv/jWjr9jrcOjRMdU1HPnAD/SX67W969PD" +
            "4jC4aLrOnH3VfZGlLEYR5fUXs47fyr/I/9fK0y68Ucf6f/5Lxf8AxNdFFqXihmES3/A+9/o8XJ/75rrzxYLD4BxUdZ+7u9t317K3" +
            "zK4aoZc5L3Pxl/mf/9DF0y68UfL/AKf/AOS8X/xNdUt14o/su6/07/li/wDy7xf3T/s10YHB4LmXufi/8y8qpZd7CXudH1l29T//" +
            "0cuDUvE8siot/lF7i3j5P/fNa17deKP7Dn/07+7/AMu8X94f7Nc1dYLF5k6qjpzJLWWy0XXrv8zbAUMvjl9Rcn2JdZdn5n//0otM" +
            "uvFHH+nf+S8X/wATR4i1HxPNYwkX/wAgmAH+jR/3W/2a3zqOCp0qdFR1nLvLZfPvYvC0cveAqvk6d5f5n//TzrXxJrkEQIsNO3Hh" +
            "f3T/AJ/frc0zXtc+X/QNO/79P/8AF1HEmFwtTFQoKUvcXdbv5drD4Zy/BqKfPL71/kf/1KGma9rnH+gad/36f/4uugu/EuuRaNdK" +
            "tjpwdoX6RPkDaefv124nDYbC4SdVTknay1W70XT5iybL8HKk1zy2fVdvQ//VzNM17XPl/wBA07/v0/8A8XXQXuva5/Yc/wDoGnfw" +
            "/wDLJ/7w/wBussuyzDe1h70t11X+RWEwOD+o1ffl8Euq7PyP/9aGLxJriIsS2GnZYc/upOB/33Uusa9rn9lw/wCgad/rh/yyf+63" +
            "+3WGZ4XDVs1UOaVoWW69X07u3yKw2X4NZZU9+W3df5H/18ez8VGaXcfD/HQf6T2/74rrtM8S9P8Ain//ACa/+wrz3gXicROs6vxO" +
            "/wAP/BDh7LLKK9v/AOS//bH/0ItP8UCNN7eH+AM/8fX/ANhWjJ4pabT7t28P9YXwPtXQYP8AsUuIsJb2WGVXd8z0+S6+v9bTkWWf" +
            "uJv2/R/Z8v8AEf/Rr6Z4l+7/AMU//wCTX/2Fbup+KVh8PXDt4f6bcD7V1O4f7FdeGwEaC9rOrpHXb/gmeDyy+Cqr2/2ZfZ8n/eP/" +
            "0qun+KDI+9vD/JOf+Pr/AOwrU1fxL/xK4f8Ain/+Ww/5ev8AZb/YrhwGWyq4lVJVdW77d/mFPLbZdUXt+n8v/wBsf//TztM17Q/l" +
            "/wBA1H/v0n/xddlpmvaHx/oGo/8AfpP/AIuowmWYn+aP3v8AyMsgwOM09+P3v/I//9StF4l0NmES2Go4H3v3acn/AL7rdXXtD/su" +
            "6/0DUf8AUv8A8sk/un/brhzDD4rFZlKSnGyfKtXstO3V3fzM8ly/GRwz9+Oz6vt6H//VfpmvaHx/oGo/9+k/+Lq5rXiXQ5dGnRbD" +
            "UCi7eRGnJ3D/AG6rOcPiaOGhSU43nJLd7J3fT0XzMcty/GPB1Xzx0hLq+z8j/9ZNM17Q/l/0DUf+/Sf/ABda2r69of8AZcP+gaj/" +
            "AK4f8sk/ut/t1rleWYn20fej97/yMIYHGf2dU9+O3d/5H//Z",
        65 =>
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAx" +
            "NDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIy" +
            "MjIyMjIyMjL/wAARCAAwAEADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUF" +
            "BAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVW" +
            "V1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi" +
            "4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAEC" +
            "AxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVm" +
            "Z2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq" +
            "8vP09fb3+Pn6/90ABAAB/9oADAMBAAIRAxEAPwDlNM8E9P3X6V2WmeCfu/uv0rmNM0zXOP8Aiaaj/wCBL/412Gn6drcab21XUcAZ" +
            "/wCPl/8AGujD0ZwjzSqpJHRkGKrafvl+J//Qw4PCHlRBVTDt6dhWqvgn/iV3X7r/AJYv2/2TWJY2GvTSb21XUeeg+0vwPzrpl0zX" +
            "P7Luv+JpqP8AqX/5eX/un3qMZiq2YYxTVRcq0jvt39X/AFsdWTV60MPJe2Wz79j/0cjTPBP3f3X6Vqa54Q2aBPEsXLBc8dtwqnY2" +
            "GtQx721XUOOg+0vyfzqfUdO12TRrl21XUckqf+Pl/wC8PeuvNcbUw0Y4anVXPO1/JX/Xb7zfLq9Z4Kq3WXwS79mf/9LE0zwT0/df" +
            "pWtrHgn/AIlcP7r/AJbDt/stVTTNM1z5f+JpqP8A4Ev/AI1o6/Y63Do0THVNRz5wA/0l+u1veu3AwlRkqlSqklqzeniazy+olWW3" +
            "mf/TytMuvFHH+n/+S8X/AMTXRRal4oZhEt/wPvf6PFyf++awbXxJrkEQIsNO3Hhf3T/n9+tzTNe1z5f9A07/AL9P/wDF1pxBVlTg" +
            "sFShG7+LbbotuvXy9SuGacnaTpw/D/I//9TF0y68UfL/AKf/AOS8X/xNdUt14o/su6/07/li/wDy7xf3T/s1gaZr2ucf6Bp3/fp/" +
            "/i66C78S65Fo10q2OnB2hfpE+QNp5+/XVGjHCU3XqU4WXp93zHlEZyoySpw2fbt6H//Vy4NS8TyyKi3+UXuLePk/981rXt14o/sO" +
            "f/Tv7v8Ay7xf3h/s1laZr2ufL/oGnf8Afp//AIuugvde1z+w5/8AQNO/h/5ZP/eH+3WFKlWxeLVepThdtdvu26GmCjKOAqpU4fBL" +
            "t2fkf//Wi0y68Ucf6d/5Lxf/ABNHiLUfE81jCRf/ACCYAf6NH/db/ZpIvEmuIixLYadlhz+6k4H/AH3Uusa9rn9lw/6Bp3+uH/LJ" +
            "/wC63+3Rm9SU8RDBU4QsneW2/RbdN35+hWFpy/s6pJ04beX+R//Xx7PxUZpdx8P8dB/pPb/viuu0zxL0/wCKf/8AJr/7CuY0zXtD" +
            "+X/QNR/79J/8XXZaZr2h8f6BqP8A36T/AOLrmpYN1qjqVKTber1f+ZHD9OCSSoP73/mf/9CLT/FAjTe3h/gDP/H1/wDYVoyeKWm0" +
            "+7dvD/WF8D7V0GD/ALFZUXiXQ2YRLYajgfe/dpyf++63V17Q/wCy7r/QNR/1L/8ALJP7p/26585nHE4mOGp0nyQeur1l9/Tb7yMk" +
            "oxWHk3Qez6vt6n//0a+meJfu/wDFP/8Ak1/9hW7qfilYfD1w7eH+m3A+1dTuH+xWbpmvaHx/oGo/9+k/+Lq5rXiXQ5dGnRbDUCi7" +
            "eRGnJ3D/AG63xHJl9JVFSfM2lFXe/wB/T/gdTLAUYzwdVewfwS6vs/M//9Krp/igyPvbw/yTn/j6/wDsK1NX8S/8SuH/AIp//lsP" +
            "+Xr/AGW/2KqaZr2h/L/oGo/9+k/+LrW1fXtD/suH/QNR/wBcP+WSf3W/26yy3L+evGUqTbb7v/MiEIf2dU/cPbu/8z//2Q==",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(65)]
    public void PacketizationUsesScanOffsetsTablesDimensionsAndLastMarker(int type)
    {
        byte[] source = Fixture(type);
        Assert.True(RtpJpeg.TryParse(source, out var image));
        Assert.Equal(type, image.Type);
        Assert.Equal(8, image.WidthBlocks);
        Assert.Equal(6, image.HeightBlocks);
        Assert.Equal(type >= 64 ? 1 : 0, image.RestartInterval);

        var packets = new List<(byte[] Data, bool Last)>();
        image.Packetize(source, (data, last) => packets.Add((data, last)), 512);
        Assert.True(packets.Count > 1);
        using var scan = new MemoryStream();
        for (int i = 0; i < packets.Count; i++)
        {
            var (data, last) = packets[i];
            Assert.InRange(data.Length, 9, 512);
            Assert.Equal(0, data[0]);
            Assert.Equal(scan.Length, (data[1] << 16) | (data[2] << 8) | data[3]);
            Assert.Equal(type, data[4]);
            Assert.Equal(255, data[5]);
            Assert.Equal(8, data[6]);
            Assert.Equal(6, data[7]);
            Assert.Equal(i == packets.Count - 1, last);
            int header = 8;
            if (type >= 64)
            {
                Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(header)));
                Assert.Equal(0xffff, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(header + 2)));
                header += 4;
            }
            if (i == 0)
            {
                Assert.Equal(0, data[header]); // MBZ
                Assert.Equal(0, data[header + 1]); // both tables 8-bit
                Assert.Equal(128, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(header + 2)));
                Assert.Equal(ExpectedTables(source), data.AsSpan(header + 4, 128).ToArray());
                header += 132;
            }
            scan.Write(data.AsSpan(header));
        }
        Assert.Equal(source.AsSpan(image.ScanOffset, image.ScanLength).ToArray(), scan.ToArray());
        byte[] reconstructed = [..source[..image.ScanOffset], ..scan.ToArray(), 0xff, 0xd9];
        Assert.Equal(source, reconstructed);
    }

    private static byte[] ExpectedTables(byte[] jpeg)
    {
        // Fixture metadata precedes entropy, with one DQT segment per table.
        var tables = new byte[128];
        for (int pos = 2; pos + 4 < jpeg.Length;)
        {
            int marker = jpeg[pos + 1];
            int length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(pos + 2));
            if (marker == 0xda) break;
            if (marker == 0xdb)
            {
                int id = jpeg[pos + 4];
                jpeg.AsSpan(pos + 5, 64).CopyTo(tables.AsSpan(id * 64));
            }
            pos += 2 + length;
        }
        return tables;
    }

    [Fact]
    public void RejectsUnsupportedOrMalformedJpegsRatherThanMislabelingThem()
    {
        Assert.False(RtpJpeg.TryParse(NativeMjpegTests.Jpeg(), out _)); // custom DHT / one matrix
        byte[] valid = Fixture();
        for (int i = 0; i < valid.Length; i++)
            Assert.False(RtpJpeg.TryParse(valid[..i], out _));
        Assert.False(RtpJpeg.TryParse([..valid, 0], out _));
        int sof = Marker(valid, 0xc0);
        byte[] progressive = (byte[])valid.Clone();
        progressive[sof + 1] = 0xc2;
        Assert.False(RtpJpeg.TryParse(progressive, out _));
        byte[] oddWidth = (byte[])valid.Clone();
        oddWidth[sof + 8] = 65;
        Assert.False(RtpJpeg.TryParse(oddWidth, out _));
        byte[] tooWide = (byte[])valid.Clone();
        tooWide[sof + 7] = 8;
        tooWide[sof + 8] = 0;
        Assert.False(RtpJpeg.TryParse(tooWide, out _));
        byte[] yuv444 = (byte[])valid.Clone();
        yuv444[sof + 11] = 0x11;
        Assert.False(RtpJpeg.TryParse(yuv444, out _));
        byte[] nonstandard = (byte[])valid.Clone();
        nonstandard[Marker(valid, 0xc4) + 21] ^= 1;
        Assert.False(RtpJpeg.TryParse(nonstandard, out _));
        byte[] rgb = [..valid[..2], 0xff, 0xee, 0, 14, .."Adobe"u8, 0, 0, 0, 0, 0, 0, 0, ..valid[2..]];
        Assert.False(RtpJpeg.TryParse(rgb, out _));
    }

    private static int Marker(byte[] data, byte marker)
    {
        for (int i = 2; i + 4 < data.Length; i += BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 2)) + 2)
            if (data[i] == 0xff && data[i + 1] == marker) return i;
        throw new InvalidOperationException("Missing JPEG marker");
    }

    [Fact]
    public void SharedQuantizationMatrixIsDuplicatedWithoutReencoding()
    {
        byte[] jpeg = Fixture();
        int sof = Marker(jpeg, 0xc0);
        jpeg[sof + 15] = jpeg[sof + 18] = 0; // U/V now select source luma table
        // Remove the unused chroma DQT segment.
        int first = Marker(jpeg, 0xdb);
        int second = first + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(first + 2)) + 2;
        Assert.Equal(0xdb, jpeg[second + 1]);
        int end = second + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(second + 2)) + 2;
        jpeg = [..jpeg[..second], ..jpeg[end..]];
        Assert.True(RtpJpeg.TryParse(jpeg, out var image));
        byte[] packet = null;
        image.Packetize(jpeg, (data, _) => packet ??= data);
        Assert.Equal(packet.AsSpan(12, 64).ToArray(), packet.AsSpan(76, 64).ToArray());
        Assert.Equal(jpeg.AsSpan(first + 5, 64).ToArray(), packet.AsSpan(12, 64).ToArray());
    }

    [Fact]
    public void MissingOrOutOfOrderRestartMarkerIsRejected()
    {
        byte[] jpeg = Fixture(65);
        int start = Marker(jpeg, 0xda);
        int restart = -1;
        for (int i = start; i + 1 < jpeg.Length; i++)
            if (jpeg[i] == 0xff && jpeg[i + 1] == 0xd0) { restart = i; break; }
        Assert.True(restart > start);
        byte[] wrong = (byte[])jpeg.Clone();
        wrong[restart + 1] = 0xd1;
        Assert.False(RtpJpeg.TryParse(wrong, out _));
        Assert.False(RtpJpeg.TryParse([..jpeg[..restart], ..jpeg[(restart + 2)..]], out _));
    }

    private static FrameData Frame(byte[] jpeg) => new()
    {
        Codec = VideoCodec.Mjpeg, RawType = 9, Width = 64, Height = 48, FrameRate = 12, Payload = jpeg
    };

    [Fact]
    public void NativeAndForcedRouteUseJpegWithoutEncoderButUnknownVariantDoesNot()
    {
        var server = new RtspServer(0, false, "", "") { SdpWaitTimeout = TimeSpan.FromMilliseconds(50) };
        try
        {
            server.PushVideo(Frame(Fixture()));
            Assert.Contains("m=video 0 RTP/AVP 26", server.Describe(false));
            Assert.Contains("a=rtpmap:26 JPEG/90000", server.Describe(RtspVideoRoute.Mjpeg, false, null, _ => { }));
            Assert.False(server.CompatibilityEncoderActive);
            server.PushVideo(Frame(NativeMjpegTests.Jpeg()));
            Assert.Throws<IOException>(() => server.Describe(RtspVideoRoute.Mjpeg, false, null, _ => { }));
            Assert.False(server.CompatibilityEncoderActive);
            server.ResetForQualityChange();
            Assert.Throws<IOException>(() => server.Describe(RtspVideoRoute.Mjpeg, false, null, _ => { }));
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public async Task TcpAndUdpJpegCoexistWithSharedH264AndRecoverAfterDroppedFrame()
    {
        var server = new RtspServer(0, false, "", "");
        byte[] jpeg = Fixture();
        server.PushVideo(Frame(jpeg));
        server.Start();
        using var tcp = new TcpClient();
        using var udpControl = new TcpClient();
        using var legacy = new TcpClient();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var rtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        string root = $"rtsp://127.0.0.1:{server.BoundPort}/live";
        try
        {
            foreach (var client in new[] { tcp, udpControl, legacy })
                await client.ConnectAsync(IPAddress.Loopback, server.BoundPort, ct);
            await Setup(tcp.GetStream(), root, "RTP/AVP/TCP;unicast;interleaved=6-7", "JPEG/90000", ct);
            await Setup(udpControl.GetStream(), root + "/mjpeg",
                $"RTP/AVP;unicast;client_port={((IPEndPoint)udp.Client.LocalEndPoint).Port}-{((IPEndPoint)rtcp.Client.LocalEndPoint).Port}", "JPEG/90000", ct);
            Assert.False(server.CompatibilityEncoderActive);

            Task legacySetup = Setup(legacy.GetStream(), root + "/h264",
                "RTP/AVP/TCP;unicast;interleaved=0-1", "H264/90000", ct);
            // Supply enough frames for the on-demand encoder without blocking
            // either JPEG client. Read their queues after negotiation.
            for (int i = 0; i < 80 && !legacySetup.IsCompleted; i++)
            {
                server.PushVideo(Frame(jpeg));
                await Task.Delay(30, ct);
            }
            await legacySetup;
            Assert.True(server.CompatibilityEncoderActive);
            server.PushVideo(Frame(jpeg));
            // Encoder output is framed at the next AUD, so continue feeding.
            Task<byte[]> legacyPacket = ReadTcp(legacy.GetStream(), 0, ct);
            for (int i = 0; i < 40 && !legacyPacket.IsCompleted; i++)
            {
                server.PushVideo(Frame(jpeg));
                await Task.Delay(30, ct);
            }
            Assert.Equal(96, (await legacyPacket)[1] & 0x7f);
            var (firstTimestamp, firstSequence) = await CheckJpegFrame(() => ReadTcp(tcp.GetStream(), 6, ct), jpeg);
            await CheckJpegFrame(async () => (await udp.ReceiveAsync(ct)).Buffer, jpeg);
            // Simulate dropping the first datagram of the next frame.
            // Its remaining fragments have a nonzero offset and the
            // following frame is independently decodable with fresh tables.
            for (int i = 0; i < 3; i++) server.PushVideo(Frame(jpeg));
            byte[] lost = await ReadTcp(tcp.GetStream(), 6, ct);
            Assert.Equal(0, (lost[13] << 16) | (lost[14] << 8) | lost[15]);
            Assert.Equal(0, lost[1] & 0x80);
            byte[] surviving = await ReadTcp(tcp.GetStream(), 6, ct);
            Assert.True(((surviving[13] << 16) | (surviving[14] << 8) | surviving[15]) > 0);
            while ((surviving[1] & 0x80) == 0) surviving = await ReadTcp(tcp.GetStream(), 6, ct);
            var (nextTimestamp, nextSequence) = await CheckJpegFrame(() => ReadTcp(tcp.GetStream(), 6, ct), jpeg);
            Assert.True(nextTimestamp > firstTimestamp);
            Assert.True(nextSequence > firstSequence);

            legacy.Close();
            Assert.True(SpinWait.SpinUntil(() => !server.CompatibilityEncoderActive, TimeSpan.FromSeconds(5)));
            Assert.Equal(2, server.GetSubscriberMetrics().Playing);
        }
        finally { server.Dispose(); }
    }

    [Fact]
    public async Task UnsupportedJpegDoesNotChangeNegotiatedPayloadType()
    {
        var server = new RtspServer(0, false, "", "");
        byte[] jpeg = Fixture();
        server.PushVideo(Frame(jpeg));
        server.Start();
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        string root = $"rtsp://127.0.0.1:{server.BoundPort}/live";
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, server.BoundPort, ct);
            await Setup(client.GetStream(), root, "RTP/AVP/TCP;unicast;interleaved=6-7", "JPEG/90000", ct);
            server.PushVideo(Frame(NativeMjpegTests.Jpeg())); // single unsupported frame is skipped
            server.PushVideo(Frame(jpeg));
            var (timestamp, _) = await CheckJpegFrame(() => ReadTcp(client.GetStream(), 6, ct), jpeg);
            Assert.Equal(15000u, timestamp); // the skipped frame occupies its time slot
            Assert.False(server.CompatibilityEncoderActive);
            for (int i = 0; i < 3; i++) server.PushVideo(Frame(NativeMjpegTests.Jpeg()));
            // The session is closed instead of changing to H264 behind its SDP.
            try { Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], ct)); }
            catch (IOException ex) when (ex.InnerException is SocketException socket &&
                socket.SocketErrorCode == SocketError.ConnectionReset) { }
            Assert.False(server.CompatibilityEncoderActive);
        }
        finally { server.Dispose(); }
    }

    private static async Task Setup(NetworkStream stream, string path, string transport, string codec, CancellationToken ct)
    {
        string sdp = await Request(stream, $"DESCRIBE {path} RTSP/1.0\r\nCSeq: 1\r\n\r\n", ct);
        Assert.Contains(codec, sdp);
        if (codec == "JPEG/90000") Assert.DoesNotContain("H264/90000", sdp);
        await Request(stream, $"SETUP {path}/trackID=0 RTSP/1.0\r\nCSeq: 2\r\nTransport: {transport}\r\n\r\n", ct);
        await Request(stream, $"PLAY {path} RTSP/1.0\r\nCSeq: 3\r\n\r\n", ct);
    }

    private static async Task<string> Request(NetworkStream stream, string request, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), ct);
        var header = new List<byte>();
        byte[] one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one, ct);
            header.Add(one[0]);
            if (header.Count >= 4 && header.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 })) break;
            Assert.True(header.Count < 16384);
        }
        string text = Encoding.ASCII.GetString(header.ToArray());
        Assert.StartsWith("RTSP/1.0 200", text);
        string length = text.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:"));
        if (length != null)
        {
            byte[] body = new byte[int.Parse(length.Split(':')[1])];
            await stream.ReadExactlyAsync(body, ct);
            text += Encoding.UTF8.GetString(body);
        }
        return text;
    }

    private static async Task<byte[]> ReadTcp(NetworkStream stream, int channel, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        Assert.Equal(0x24, header[0]);
        Assert.Equal(channel, header[1]);
        byte[] rtp = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
        await stream.ReadExactlyAsync(rtp, ct);
        return rtp;
    }

    private static async Task<(uint Timestamp, ushort Sequence)> CheckJpegFrame(Func<Task<byte[]>> read, byte[] original)
    {
        Assert.True(RtpJpeg.TryParse(original, out var image));
        using var scan = new MemoryStream();
        uint timestamp = 0;
        ushort sequence = 0;
        bool first = true;
        while (true)
        {
            byte[] rtp = await read();
            Assert.InRange(rtp.Length, 21, RtpJpeg.MaxPayload + 12);
            Assert.Equal(26, rtp[1] & 0x7f);
            uint currentTimestamp = BinaryPrimitives.ReadUInt32BigEndian(rtp.AsSpan(4));
            ushort currentSequence = BinaryPrimitives.ReadUInt16BigEndian(rtp.AsSpan(2));
            if (first) timestamp = currentTimestamp;
            else Assert.Equal(unchecked((ushort)(sequence + 1)), currentSequence);
            sequence = currentSequence;
            Assert.Equal(timestamp, currentTimestamp);
            int offset = (rtp[13] << 16) | (rtp[14] << 8) | rtp[15];
            Assert.Equal(scan.Length, offset);
            int header = 20;
            if (first)
            {
                Assert.Equal(128, BinaryPrimitives.ReadUInt16BigEndian(rtp.AsSpan(header + 2)));
                Assert.Equal(ExpectedTables(original), rtp.AsSpan(header + 4, 128).ToArray());
                header += 132;
            }
            scan.Write(rtp.AsSpan(header));
            first = false;
            if ((rtp[1] & 0x80) != 0) break;
        }
        Assert.Equal(original.AsSpan(image.ScanOffset, image.ScanLength).ToArray(), scan.ToArray());
        return (timestamp, sequence);
    }
}
