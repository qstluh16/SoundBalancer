// The built-in user manual (shown from 설정).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace SoundBalancer
{
    static class Manual
    {
        /// <summary>User manual as (style, text) paragraphs. Styles: title, lead, h1, h2, p, li, tip, warn.</summary>
        public static List<KeyValuePair<string, string>> Content(string unit)
        {
            var m = new List<KeyValuePair<string, string>>();
            Action<string, string> a = (k, t) => m.Add(new KeyValuePair<string, string>(k, t));
            a("title", AppInfo.Name + " 사용 설명서");
            a("lead", "여러 앱의 소리 크기를 자동으로 맞춰 주는 프로그램입니다. Windows 볼륨 믹서의 앱별 볼륨을 " +
                      "대신 움직여 주기 때문에, 각 앱의 소리 자체를 바꾸지 않고 안전하게 동작합니다.");

            string change = unit == "LUFS" ? "LU" : "dB";      // of a difference
            a("h1", "1. 무엇을 할 수 있나요?");
            a("p", "두 가지 기능이 왼쪽 메뉴에 나뉘어 있고, 홈이나 각 화면의 스위치로 따로 켜고 끕니다. 함께 켜면 동시에 작동합니다.");
            a("li", "말할 때 줄이기 — 디스코드 같은 앱에서 소리가 나거나 내가 마이크에 말하면 음악·게임 같은 다른 앱 소리를 " +
                    "줄입니다. 대화가 게임 소리에 묻히지 않게 해 줍니다. (예전 이름: 더킹)");
            a("li", "소리 크기 맞추기 — Windows의 '음량 평준화'처럼 앱 소리 크기를 계속 들으면서 정한 크기에 맞춥니다. 앱마다 " +
                    "따로 맞추므로 게임을 바꿔도 비슷한 크기로 들립니다. (예전 이름: 노멀라이즈)");

            a("h1", "2. 빠르게 시작하기");
            a("li", "1단계 — 왼쪽 메뉴의 '말할 때 줄이기'를 열고 '이 소리가 나면' 상자의 [+ 앱 추가]로 디스코드 같은 앱을 넣습니다. 내가 말할 때도 줄이려면 '내 마이크'를 켭니다.");
            a("li", "2단계 — 왼쪽 아래의 스위치를 켜면 시작합니다. 등록하지 않은 앱은 모두 '그 밖의 앱'의 값을 따릅니다.");
            a("li", "3단계 — 게임이나 음악 앱에 다른 값을 쓰고 싶으면 '이 앱들을 줄이기' 상자의 [+ 앱 추가]로 넣고 앱마다 정합니다.");
            a("p", "스위치를 끄거나 프로그램을 종료하면 모든 앱 볼륨이 원래대로 돌아갑니다.");

            a("h1", "3. 화면 보는 법");
            a("li", "홈 — 지금 무엇을 하고 있는지 보여 줍니다. 값은 여기서 바꾸지 않고, 두 기능을 켜고 끄는 스위치만 있습니다. 꺼 둔 앱과 마이크는 나오지 않습니다.");
            a("li", "홈의 막대 — 꽉 찬 부분이 지금 들리는 크기이고, 그중 초록이 키운 만큼입니다. 회색 빗금은 줄인 만큼입니다. '최대'는 앱 볼륨이 끝(100%)까지 올라가 더 키울 수 없다는 뜻입니다. 오른쪽으로 갈수록 큰 소리입니다. 세로선은 정해 둔 기준이나 목표 크기입니다.");
            a("li", "동그란 손잡이 — 작동 기준이나 목표 크기입니다. 옆 칸에 숫자로 직접 쓸 수도 있습니다. 바로 아래 가는 막대는 지금 소리 크기입니다. 끌어서 바꾸고, 한 번 누른 뒤 화살표 키로 1씩 옮길 수도 있습니다. " +
                    "바꾸면 바로 적용되고 저장됩니다.");
            a("li", "× — 그 화면의 목록에서만 앱을 뺍니다. 뺀 앱은 그 화면의 '그 밖의 앱' 값을 따르고, 다른 화면에는 그대로 남습니다.");
            a("li", "앱 줄의 스위치 — 끄면 그 기능이 그 앱을 아예 건드리지 않습니다.");
            a("li", "그 밖의 앱 — 등록하지 않은 앱이 모두 따르는 기본값입니다. 제외 목록의 앱에는 적용되지 않습니다. " +
                    "'이 소리가 나면'에 넣은 앱은 말할 때 줄이지 않지만, 소리 크기 맞추기는 똑같이 적용됩니다. 새로 추가한 앱도 이 값에서 시작합니다.");

            a("li", "키보드 — Tab 키로 옮겨 다니고 스페이스나 엔터로 누릅니다.");
            a("li", "왜 줄었나요? — 왼쪽 메뉴에 있습니다. 언제, 누구의 말소리 때문에, 어떤 앱이 얼마나 줄었는지 최근 100개까지 보여 줍니다. " +
                    "숫자는 들린 크기가 아니라 줄인 양이고, 남은 볼륨은 원래 볼륨을 100%로 본 값입니다. 기록은 저장하지 않으며 프로그램을 끄면 사라집니다.");
            a("li", "소리를 잴 수 없음 — Windows가 그 앱의 소리를 들려주지 않는 상태입니다. 몇 초마다 다시 시도합니다.");
            a("h2", "트레이 아이콘 (작업 표시줄 오른쪽)");
            a("li", "아이콘 — 초록은 켜짐, 파랑은 지금 줄이는 중, 회색은 꺼짐입니다.");
            a("li", "왼쪽 클릭 — 지금 상태와 소리 나는 앱을 보여 주는 작은 창이 열립니다. 다른 곳을 누르면 닫힙니다. " +
                    "여기서 쓰는 줄이는 비율은 '그 밖의 앱'에 적용됩니다.");
            a("li", "오른쪽 클릭 — 켜고 끄기, 쉬기, 창 열기, 완전히 종료를 고르는 메뉴입니다.");
            a("li", "30분 쉬기 — 모든 볼륨을 되돌리고 쉬다가 30분 뒤 저절로 다시 켜집니다.");

            a("h1", "4. 말할 때 줄이기");
            a("h2", "이 소리가 나면");
            a("li", "기준 — 이 앱 소리가 이 값보다 커지면 다른 앱을 줄입니다. 숨소리나 잡음에 반응하면 올리고(예: −40 → −30), " +
                    "말소리에 반응이 늦으면 내리세요.");
            a("li", "말해 보고 정하기 — 6초 동안 소리를 재서 잡음과 말소리 크기를 알려 주고 알맞은 기준을 추천합니다. " +
                    "재는 동안 실제로 소리가 나고 있어야 합니다.");
            a("li", "내 마이크 — 마이크를 직접 열지 않고, 디스코드처럼 이미 마이크를 쓰는 앱의 소리 크기(최고점)를 읽습니다. 그래서 " +
                    "블루투스 헤드셋이 통화용 저음질로 바뀌지 않습니다. 대신 마이크를 쓰는 앱이 있을 때(통화 중)만 작동합니다. " +
                    "쓰지 않으면 스위치를 끄세요. 정한 기준은 기억합니다.");
            a("h2", "줄이는 방식");
            a("li", "크기 비례 — 기준을 넘는 부분만 비율만큼 줄입니다. 조용한 장면은 그대로 두고 큰 장면만 줄어 자연스럽습니다. " +
                    "예) 기준 −50, 4:1에서 앱이 −30이면 넘는 20을 5로 줄여 15 " + change + "를 줄입니다. " +
                    "비율은 1부터 10까지이고, 10보다 크게 쓰거나 10에서 한 칸 더 올리면 ∞(무한)가 되어 기준보다 크게 들리지 않게 합니다.");
            a("li", "볼륨 % — 소리 크기와 상관없이 정한 음량으로 줄입니다. 30%면 원래 볼륨의 30%가 됩니다.");
            a("h2", "속도와 돌아올 때");
            a("li", "줄어드는 속도 / 돌아오는 속도 — 크기 비례 방식에서 끝까지 줄어들고 돌아오는 데 걸리는 시간입니다. 0이면 즉시입니다. " +
                    "최근 0.5초 중 가장 큰 소리를 기준으로 줄이므로 잠깐 조용해졌다 커져도 첫소리부터 줄어 있습니다.");
            a("li", "기준 근처에서 부드럽게 — 기준 앞뒤로 줄이기가 서서히 걸리는 폭입니다. 0이면 기준에서 바로 걸립니다.");
            a("li", "줄어드는 시간 · 돌아오는 시간 · 모양 — 볼륨 % 방식에서 볼륨이 움직이는 시간과 모양입니다. 모양이 잘 들리게 " +
                    "하려면 300 ms 이상으로 두세요.");
            a("li", "말이 끝난 뒤 기다리기 — 소리가 멈춘 뒤에도 이 시간 동안 줄인 상태를 유지합니다.");
            a("li", "이보다 짧은 소리는 무시 — 키보드 소리나 알림음처럼 짧은 소리에는 줄이지 않습니다.");
            a("li", "줄이는 동안 말하는 앱 키우기 — 디스코드 같은 앱을 이만큼 키웁니다. 그 앱 볼륨에 여유가 있을 때만 됩니다.");
            a("li", "끝난 뒤 음량 — 줄이기 전 음량으로 돌아갈지, 정한 음량(%)으로 돌아갈지 고릅니다. 소리 크기 맞추기가 맡은 앱은 언제나 맞춘 크기로 돌아갑니다.");
            a("li", "최소 볼륨 — '앱과 기준'에 있습니다. 크기 비례 방식에서 앱마다 정하는 최소 음량입니다. 0이면 제한이 없습니다.");

            a("h1", "5. 소리 크기 맞추기");
            a("li", "목표 — 앱을 이 크기에 맞춥니다. −20 " + unit + " 정도에서 시작해 들어 보며 조절하세요. 오른쪽으로 갈수록 크게 들립니다.");
            a("li", "동작 — 커지는 소리는 빨리 줄이고, 작아지면 천천히 키웁니다. 두 속도는 앱마다 정할 수 있습니다. 갑자기 큰 소리의 첫머리는 잠깐 들릴 수 있습니다.");
            a("li", "함께 켜면 — 먼저 크기를 맞춘 다음, 말할 때 거기서 더 줄입니다. 줄어 있는 동안은 크기를 새로 판단하지 않습니다.");
            a("h2", "앱마다 정하는 값과 함께 쓰는 값");
            a("li", "줄이는 속도 — 커진 소리를 4 " + change + "쯤 줄이는 데 걸리는 시간입니다(기본 200 ms). 짧으면 빨리, 길면 천천히 줄입니다. 길게 두면 갑자기 큰 소리가 그만큼 오래 들립니다. 0은 바로 줄여서 소리가 출렁일 수 있습니다.");
            a("li", "다시 키우는 속도 — 작아진 소리를 4 " + change + "쯤 다시 키우는 데 걸리는 시간입니다(기본 1500 ms). 짧으면 빨리, 길면 천천히 키웁니다. 0은 바로 키워서 소리가 출렁일 수 있습니다. " +
                    "목록에 넣은 앱마다 따로 정합니다. 통화 앱은 짧게(500), 음악 앱은 길게(5000) 두는 것이 어울립니다.");
            a("li", "이보다 작으면 쉬는 중으로 보기 — 이보다 작은 소리에는 볼륨을 키우지 않아서 대화 사이의 잡음이 커지지 않습니다.");
            a("li", "볼륨을 이 아래로 내리지 않기 — 앱 볼륨을 이 값 ~ 100% 사이에서 정합니다.");
            a("li", "100% 넘게 키우기 — 100%에서도 목표보다 작은 앱이 있으면 Windows 전체 볼륨을 올리고 나머지 앱을 그만큼 내립니다. " +
                    "전체 볼륨이 이미 최대이면 더 키울 수 없고, 프로그램을 끄면 되돌립니다. 키운 채로 헤드폰을 뽑았으면 다시 꽂을 때 되돌립니다. 기본은 꺼져 있습니다.");

            a("h1", "6. 단축키와 설정");
            a("li", "소리 크기 재는 방식 — LUFS일 때 줄이거나 키운 양은 LU로 나옵니다(1 LU는 1 dB와 같습니다). LUFS는 사람 귀가 느끼는 크기에 가깝게, RMS는 모든 음을 똑같이 잽니다. LUFS가 보통 2~3 큰 " +
                    "숫자로 나오므로 바꾼 뒤에는 기준과 목표를 다시 맞춰 주세요.");
            a("li", "볼륨을 부드럽게 바꾸기 — 볼륨을 잘게 나눠 미끄러지듯 바꿔서 '툭툭' 소리를 줄입니다.");
            a("li", "말이 안 되게 큰 측정값은 믿지 않기 — 일부 게임은 볼륨을 줄여도 잰 소리가 그대로입니다. 앱마다 처음 한 번 볼륨을 " +
                    "±1 dB쯤 흔들어 그런 앱인지 알아내 기억하는데(1~몇 분), 그동안 그 앱을 0까지 내리지 않게 지켜 줍니다. " +
                    "대신 −5보다 큰 앱은 −5인 것처럼 덜 줄어듭니다.");
            a("li", "볼륨을 바꾸고 측정에 나타나기까지 — PC마다 다른 지연 시간을 쓰는 동안 스스로 재서 맞춥니다. 이상하면 [다시 재기]를 누르세요.");
            a("li", "앱마다 알아낸 볼륨 반응 — 볼륨을 줄이면 잰 소리도 따라 작아지는 앱인지 알아낸 결과입니다. 실행 파일 이름이 같은 게임도 폴더로 구분합니다. " +
                    "어떤 앱이 이상하게 작거나 크면 [보고 지우기]에서 그 앱을 지우세요. 다음에 소리가 날 때 다시 알아냅니다.");
            a("li", "단축키 — 다른 프로그램이나 게임을 쓰는 중에도 전체, 말할 때 줄이기, 소리 크기 맞추기를 켜고 끄거나 30분 쉬게 합니다. 칸을 누르고 쓸 키를 누르세요. " +
                    "모든 키와 마우스 가운데·옆 버튼을 쓸 수 있습니다(왼쪽·오른쪽 클릭은 제외). 바꾸지 않으려면 다른 곳을 누르고, 없애려면 [×]를 누르세요. " +
                    "F1~F11이나 Ctrl+Alt+글자는 Windows가 이 프로그램에만 알려 줍니다. 그 밖의 키는 원래 하던 일도 그대로 하면서 작동하므로, 글자 하나로 정하면 채팅할 때도 작동합니다.");
            a("li", "단축키와 개인 정보 — 글자 하나나 마우스 버튼 같은 키를 정했을 때만 어떤 키가 눌렸는지 봅니다. 정한 키인지 비교만 하고 저장하거나 보내지 않습니다. " +
                    "이런 키는 관리자 권한으로 실행한 게임이 앞에 있으면 안 될 수 있으니, 그때는 F1~F11이나 Ctrl+Alt+글자를 쓰세요. Ctrl+Alt+Delete처럼 Windows가 쓰는 키도 안 될 수 있습니다.");
            a("li", "다크 모드 — 창을 어두운 색으로 바꿉니다. 누르면 바로 바뀝니다.");
            a("li", "자동으로 실행 — 컴퓨터를 켜면 자동으로 실행되고 시작합니다. 마지막으로 연 버전이 %LOCALAPPDATA%\\SoundBalancer 폴더에 " +
                    "복사되어 실행되므로, 내려받은 파일을 옮기거나 지워도 유지됩니다.");
            a("li", "트레이에서 계속 실행 — 창을 닫으면 작업 표시줄 오른쪽 트레이로 숨습니다. 꺼 두면 창을 닫을 때 프로그램도 종료됩니다.");
            a("li", "제외 목록 — 절대 건드리지 않을 앱이나 오디오 세션을 고릅니다. 두 기능의 목록에 직접 넣은 앱은 그 기능의 설정이 우선합니다.");
            a("li", "진단 로그 저장 — 문제가 생겼을 때 동작 기록을 파일로 저장합니다.");
            a("li", "업데이트 확인 — 깃허브에 새 버전이 있으면 받아서 바꾸고 다시 켭니다. 옛 파일은 휴지통으로 갑니다. 창을 처음 열 때도 " +
                    "확인해서 버전마다 한 번만 알려 줍니다. 깃허브에 버전만 물어보며, 설정이나 소리 정보는 보내지 않습니다.");

            a("h1", "7. 자주 묻는 질문");
            a("h2", "소리가 '툭툭' 끊기듯 바뀌어요");
            a("p", "'볼륨을 부드럽게 바꾸기'가 켜져 있는지 확인하고, 줄어들고 돌아오는 시간을 조금 늘려 보세요.");
            a("h2", "너무 자주 / 너무 늦게 줄어들어요");
            a("p", "[말해 보고 정하기]로 알맞은 기준을 찾아 보세요. 키보드 소리에 반응하면 '이보다 짧은 소리는 무시'를 100~200 ms로 두세요.");
            a("h2", "소리 크기 맞추기가 소리를 키우지 않아요");
            a("p", "볼륨 100%에서도 목표보다 작은 앱은 더 키울 수 없습니다. '100% 넘게 키우기'를 켜거나 목표를 낮추세요.");
            a("h2", "조용한 장면에서 소리가 너무 커져요 / 강약이 사라져요");
            a("p", "'다시 키우는 속도'에서 그 앱의 시간을 3000~12000 ms로 늘려 보세요.");
            a("h2", "볼륨 믹서에서 '사운드 밸런서' 볼륨을 낮춰도 되나요?");
            a("p", "됩니다. 이 프로그램은 소리를 내지 않지만, 그 볼륨이 낮으면 측정값도 함께 작아지는 Windows 특성이 있어 " +
                   "자동으로 보정합니다. 다만 음소거하면 아무것도 잴 수 없습니다.");
            a("h2", "볼륨 믹서 슬라이더를 직접 움직여도 되나요?");
            a("p", "됩니다. 조절 중에 슬라이더를 움직이면 그 위치를 새 기준 음량으로 받아들입니다. 소리 크기 맞추기는 슬라이더 " +
                   "위치와 상관없이 목표 음량에 맞춰 볼륨을 다시 맞춥니다.");
            a("h2", "헤드셋과 스피커를 바꿔 끼워도 되나요?");
            a("p", "됩니다. 연결된 모든 출력 장치의 앱 소리를 함께 살핍니다. 볼륨을 줄여 둔 상태에서 헤드셋을 뽑으면, " +
                   "다시 꽂았을 때 그 앱 볼륨을 원래대로 되돌립니다.");
            a("h2", "프로그램이 갑자기 꺼지면 볼륨이 줄어든 채로 남나요?");
            a("p", "다음에 실행할 때 이전에 조절했던 볼륨을 자동으로 원래대로 되돌립니다.");
            a("h2", "줄어든 동안 게임을 끄면(또는 PC를 끄면) 어떻게 되나요?");
            a("p", "Windows는 앱이 꺼진 뒤에 바꾼 볼륨은 기억하지 않아서, 그 앱이 다음에 줄어든 볼륨으로 켜집니다. " +
                   "사운드 밸런서는 이것을 기억해 두었다가 그 앱이 다시 켜질 때(켜져 있으면 바로, 아니면 켤 때) " +
                   "원래 볼륨으로 되돌립니다. 그래서 끌 때마다 볼륨이 점점 작아지는 일이 없습니다.");
            a("h2", "실수로 두 번 실행하면 어떻게 되나요?");
            a("p", "이미 실행 중인 사운드 밸런서(이전 버전 포함)가 있으면 '실행 중인 것을 종료하고 이 버전으로 실행할까요?'라고 " +
                   "묻습니다. [예]를 누르면 기존 것을 닫고, 기존 것이 줄여 둔 볼륨은 원래대로 되돌린 뒤 시작합니다. " +
                   "두 개가 동시에 돌면 서로 볼륨을 움직여 이상하게 동작하기 때문입니다.");
            a("h2", "메모리를 얼마나 쓰나요?");
            a("p", "켜 둔 기능과 앱 수에 따라 다르지만 보통 수십 MB입니다. 창을 트레이로 숨기면 쓰지 않는 메모리를 " +
                   "Windows에 돌려줍니다.");
            return m;
        }
    }

    class ManualForm : Form
    {
        public ManualForm(string unit)
        {
            AutoScaleMode = AutoScaleMode.None;
            Text = AppInfo.Name + " 사용 설명서";
            BackColor = Theme.Surface;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MinimumSize = new Size(Theme.Px(420), Theme.Px(360));
            Icon = Ui.AppIconAt(SystemInformation.IconSize);

            var footer = new HBox(Theme.Surface) { Padding = Ui.P(16, 10, 16, 10), BorderColor = Theme.Border, BorderTopOnly = true, Dock = DockStyle.Bottom };
            footer.Right(new FlatButton("닫기", Close, "primary", null, 22));
            footer.Left(new Txt(AppInfo.Title, Theme.F(8), Theme.Muted, Theme.Surface));
            footer.Height = footer.MeasureSize(0).Height;
            footer.Resize += (s, e) => footer.DoLayout();

            var holder = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = Ui.P(22, 16, 8, 8) };
            var text = Theme.Native(new RichTextBox
            {
                Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
                ReadOnly = true, Font = Theme.F(10), ScrollBars = RichTextBoxScrollBars.Vertical, Cursor = Cursors.Arrow,
                DetectUrls = false, ShortcutsEnabled = true,
            });
            text.BackColor = Theme.Surface;
            holder.Controls.Add(text);
            Controls.Add(holder);
            Controls.Add(footer);
            Fill(text, unit);
            text.SelectionStart = 0;
            text.ScrollToCaret();
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.Frame(this); }

        static void Fill(RichTextBox box, string unit)
        {
            int indent = Theme.Px(18);
            Action<string, Font, Color, Color, int, int> put = (s, font, fg, bg, left, hanging) =>
            {
                box.SelectionStart = box.TextLength;
                box.SelectionLength = 0;
                box.SelectionFont = font;
                box.SelectionColor = fg;
                box.SelectionBackColor = bg;
                box.SelectionIndent = left;
                box.SelectionHangingIndent = hanging;
                box.AppendText(s);
            };
            Action<float> gap = size => put("\n", Theme.F(size), Theme.Ink, Theme.Surface, 0, 0);
            foreach (var item in Manual.Content(unit))
            {
                string body = item.Value;
                switch (item.Key)
                {
                    case "title": put(body + "\n", Theme.F(16, true), Theme.Ink, Theme.Surface, 0, 0); gap(4); break;
                    case "lead": put(body + "\n", Theme.F(10), Theme.Muted, Theme.Surface, 0, 0); gap(6); break;
                    case "h1": gap(9); put(body + "\n", Theme.F(13, true), Theme.Accent, Theme.Surface, 0, 0); gap(3); break;
                    case "h2": gap(5); put(body + "\n", Theme.F(10, true), Theme.Ink, Theme.Surface, 0, 0); break;
                    case "li":
                    {
                        int sep = body.IndexOf(" — ", StringComparison.Ordinal);
                        put("•  ", Theme.F(10), Theme.Ink, Theme.Surface, indent / 2, indent);
                        if (sep > 0)
                        {
                            put(body.Substring(0, sep), Theme.F(10, true), Theme.Ink, Theme.Surface, indent / 2, indent);
                            put(body.Substring(sep) + "\n", Theme.F(10), Theme.Ink, Theme.Surface, indent / 2, indent);
                        }
                        else put(body + "\n", Theme.F(10), Theme.Ink, Theme.Surface, indent / 2, indent);
                        gap(2);
                        break;
                    }
                    case "tip": gap(3); put(body + "\n", Theme.F(10), Theme.Ink, Theme.AccentSoft, indent / 2, 0); gap(3); break;
                    case "warn": gap(3); put(body + "\n", Theme.F(10), Theme.Ink, Theme.WarnSoft, indent / 2, 0); gap(3); break;
                    default: put(body + "\n", Theme.F(10), Theme.Ink, Theme.Surface, 0, 0); gap(2); break;
                }
            }
        }
    }
}
