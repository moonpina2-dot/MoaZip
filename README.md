# 모아집 (MoaZip)

Windows x64에서 ZIP과 7Z를 만들고 여러 형식의 압축 파일을 풀 수 있는 한국어 데스크톱 앱입니다. Windows 10·11과 .NET Framework 4.8 이상에서 동작하도록 만들었습니다. 별도 7-Zip 설치 없이 동봉한 엔진을 사용합니다.

## 바로 실행하기

**[Windows 64비트용 ZIP 다운로드](https://github.com/moonpina2-dot/MoaZip/releases/download/v1.0.0/MoaZip-1.0.0-win-x64.zip)** · [릴리스 정보](https://github.com/moonpina2-dot/MoaZip/releases/tag/v1.0.0)

1. `MoaZip-1.0.0-win-x64.zip`을 다운로드합니다.
2. 파일을 오른쪽 클릭하고 **모두 압축 풀기**를 선택합니다.
3. `MoaZip` 폴더에서 **MoaZip.exe**를 실행합니다. `7z.dll`과 설정 파일은 실행 파일과 같은 폴더에 두세요.

![모아집 첫 화면](docs/home.png)

| 할 일 | 사용 방법 |
|---|---|
| 압축 파일 열기 | 파일을 놓거나 Ctrl+O를 누릅니다. 여러 개를 고르면 일괄 풀기가 열립니다. |
| 필요한 파일만 풀기 | Ctrl+F로 찾고 항목을 선택한 뒤 Ctrl+Enter를 누릅니다. 선택이 없으면 표시된 전체 결과를 풉니다. |
| 폴더별로 보기 | 폴더를 더블 클릭해 그 경로를 검색합니다. Esc로 검색을 해제합니다. |
| 미리 보기 | 이미지 또는 텍스트를 더블 클릭합니다. 텍스트는 1 MiB, 이미지는 16 MiB와 4천만 화소까지 지원합니다. |
| 압축 만들기 | Ctrl+N을 누르고 파일이나 폴더를 놓습니다. ZIP 또는 7Z, 압축 수준, 분할 크기, 암호를 선택합니다. |
| 분할 압축 풀기 | 같은 이름의 조각을 한 폴더에 모으고 `.zip.001` 또는 `.7z.001`을 엽니다. |
| 손상 확인 | 첫 화면의 무결성 검사에서 파일을 여러 개 선택할 수 있습니다. 결과는 작업 기록에 표시됩니다. |
| 작업 취소 | 진행 화면에서 Esc를 누릅니다. 이미 완료한 일괄 작업 결과는 유지합니다. |
| 탐색기 연동 | 설정에서 우클릭 메뉴를 켭니다. Windows 11에서는 ‘더 많은 옵션 표시’에 나타날 수 있습니다. 앱을 옮기거나 삭제하기 전에 꺼 주세요. |

![압축 파일에서 항목 검색 및 선택](docs/browse.png)

### 저장 동작

- 압축은 원본 옆에 새 이름을 제안합니다. 같은 이름을 직접 지정하면 기존 파일을 보존하고 중단합니다.
- 풀기 기본 위치는 압축 파일 옆입니다. 일괄 풀기에서는 첫 번째 파일의 폴더가 공통 기본 경로입니다. 화면에서 변경할 수 있습니다.
- 자동 폴더 정리를 켜면 최상위 항목이 한 개일 때 그대로 꺼내고, 여러 개일 때 파일명으로 묶습니다. 꺼 두면 항상 새 폴더를 만듭니다. 이름이 겹치면 (2), (3) 순서로 구분합니다.
- `.tar.gz`, `.tgz`, `.tar.xz` 등은 ‘TAR까지 풀기’로 두 단계를 한 번에 처리합니다. 이때 임시 TAR와 최종 결과를 함께 저장할 공간이 필요합니다. 파일 목록과 무결성 검사는 바깥쪽 압축 파일 기준입니다.
- 작업 기록과 입력한 암호는 창을 닫으면 사라집니다. 파일 연결, 시작 프로그램, 반디집 설정은 바꾸지 않습니다.

### 지원 범위

ZIP과 7Z를 생성합니다. AES-256을 선택하려면 암호 설정을 켜세요. ZIP 암호에는 인쇄 가능한 ASCII 문자를 사용하며 파일명은 보입니다. 7Z는 한글 암호를 사용할 수 있고 파일명도 암호화합니다. 분할 크기는 1024 단위이며 ZIP 분할은 7-Zip 방식인 `.zip.001`을 사용합니다.

ZIP·7Z·RAR·TAR·GZ·XZ·BZ2·ZST·CAB·ISO 등을 읽을 수 있도록 구현했습니다. 기존 압축 파일의 직접 편집, 손상 복구, RAR 생성, ALZ·EGG, 분할 RAR 및 `.z01` 묶음은 지원 대상에서 제외했습니다. 파일 시스템 링크, 윈도우 예약 이름, 상위 폴더 탈출, 중복 경로 및 깊이 512단계를 넘는 항목은 차단합니다. 무결성 검사는 형식에 내장된 검사를 사용하며, 별도 악성코드 검사는 제공하지 않습니다.

### 명령줄

아래 인수는 앱 창을 열어 작업을 시작합니다. 자동 풀기는 현재 경로에 있는 파일을 덮어쓰지 않습니다.

```powershell
.\MoaZip.exe --open "D:\자료\설계.zip"
.\MoaZip.exe --pack "D:\문서" "D:\보고서.pdf"
.\MoaZip.exe --extract "D:\자료\원본.7z"
.\MoaZip.exe --test "D:\자료\문서.zip" "D:\자료\기록.7z"
```

## 개발과 검증

.NET 10 SDK와 Python 3를 사용합니다. Windows x64의 PowerShell에서 `python build.py --test`를 실행하거나, Windows 실행 파일을 호출할 수 있는 WSL에서 다음 명령을 실행합니다. 빌드가 끝나면 `dist/MoaZip/`에 실행 파일이, `dist/`에 배포용 ZIP이 생깁니다. Python 없이 앱만 빌드할 때는 `dotnet build src -c Release`를 실행합니다.

```sh
python3 build.py --test
```

- [설치 구조와 설계 비교](docs/design.md)
- [동일 자료 ZIP 생성 속도 및 크기 비교](benchmarks/README.md)
- [압축 엔진 회귀 테스트](tests/Program.cs)와 [WPF 화면 테스트](ui-tests/Program.cs)
- [7-Zip 26.07 x64 원본](https://github.com/ip7z/7zip/releases/tag/26.07)에서 추출한 `7z.dll`을 변경 없이 포함합니다. [저작권 및 라이선스](vendor/7zip/License.txt)는 실행 폴더에도 있습니다.

### WSL에서 SDK를 작업 폴더에만 두는 방법

개발용 SDK가 없다면 이 프로젝트를 빌드할 때 사용한 다음 절차로 준비할 수 있습니다. 이미 만들어진 Windows 앱을 실행할 때는 필요하지 않습니다.

```sh
mkdir -p .build
curl -fsSL https://dot.net/v1/dotnet-install.sh -o .build/dotnet-install.sh
bash .build/dotnet-install.sh --version 10.0.405 --install-dir "$PWD/.build/dotnet" --no-path
python3 build.py --test
```
