# 모아집 (MoaZip)

**Windows용 압축 프로그램 한 파일**로 ZIP, 7Z, MOA 압축과 복원, 무결성 검사, 목록 보기, 명령줄 작업을 할 수 있습니다. Windows 10·11 x64와 .NET Framework 4.8 이상에서 실행합니다. 별도 압축 프로그램이나 함께 복사할 DLL은 없습니다.

**[MoaZip.exe 다운로드](https://github.com/moonpina2-dot/MoaZip/releases/latest/download/MoaZip.exe)** · [ZIP 다운로드](https://github.com/moonpina2-dot/MoaZip/releases/download/v1.3.0/MoaZip-1.3.0-win-x64.zip) · [릴리스 정보](https://github.com/moonpina2-dot/MoaZip/releases/tag/v1.3.0)

1. `MoaZip.exe`를 계속 쓸 위치에 저장하고 실행합니다. ZIP을 받았다면 압축을 풀어 실행 파일 하나만 꺼내세요.
2. 기존 사용자는 창을 닫고 같은 위치의 실행 파일을 교체합니다. 예전 배포판에 딸려 온 압축 도구와 DLL은 필요하지 않습니다.

![모아집 첫 화면](docs/home.png)

## 형식과 압축 수준 고르기

**새로 압축**에서 7Z나 MOA를 고르면 초고속이 기본으로 선택됩니다.

| 목적 | 형식과 수준 | 특징 |
|---|---|---|
| 7-Zip·반디집 사용자와 공유 | **7Z · 초고속** | 파일마다 Deflate 또는 저장 방식을 선택합니다. |
| 작은 파일을 묶어 보관 | **7Z · 최대 압축** | 개별 파일이 모두 16 MiB 이하면 작은 파일끼리 묶어 LZMA 압축을 시도합니다. |
| 빠른 로컬 백업 | **MOA · 초고속** | 512 KiB 단위로 병렬 압축합니다. 같은 블록은 한 번만 기록합니다. |
| 같은 내용이 반복되는 백업 | **MOA · 최대 압축** | 블록을 최대 8 MiB까지 합치고 반복되는 내용을 찾습니다. |
| 파일명까지 암호화 | **7Z · 표준 또는 최대 압축** | 암호 설정을 켜면 초고속에서 표준으로 전환합니다. |
| ZIP으로 공유 | **ZIP · 표준** | ZIP 기본값을 유지합니다. |

MOA는 모아집 전용 형식입니다. 1.3은 1.1과 1.2의 MOA를 모두 읽습니다. 1.3에서 일반적인 단일 MOA는 1.1에서도 읽을 수 있는 v1으로 저장합니다. 분할 초고속 MOA와 호환 모드의 초고속 MOA는 v2이므로 받는 쪽에 1.2 이상이 필요합니다. [MOA 파일 구조](docs/moa-format.md)

## 1.3의 성능

64 MiB 분량의 로그 파일 8개를 같은 Windows 11 PC에서 처리했습니다. 시간은 명령줄 실행부터 종료까지 예열 후 3회 중앙값이며, 크기 변화는 1.1 기준입니다.

| 형식 | 압축 시간 1.1 → 1.3 | 해제 시간 1.1 → 1.3 | 크기 변화 |
|---|---:|---:|---:|
| 7Z 초고속 | 160.0 → 38.7 ms | 154.2 → 33.2 ms | −19.65% |
| MOA 초고속 | 105.7 → 39.9 ms | 143.9 → 31.5 ms | −10.99% |
| ZIP 표준 | 821.0 → 42.9 ms | 275.9 → 33.4 ms | −1.44% |

[버전별 실측 결과와 재현 방법](benchmarks/1.3.0.md)에서 1.1·1.2·1.3의 속도와 최대 메모리, 압축 후 크기와 첫 창 응답 시간을 비교할 수 있습니다. 성능 차이는 입력과 작업에 따라 달라집니다. 예를 들어 1.1에서 만든 ZIP의 무결성 검사는 233ms에서 30ms로 줄었고, 최대 메모리 사용량은 22.9 MiB에서 23.5 MiB로 늘었습니다.

일반 ZIP과 7Z 초고속·빠르게·표준은 Deflate 또는 원본 저장을 사용합니다. 7Z 최대 압축에서도 16 MiB를 넘는 파일이 하나라도 있으면 이 방식을 사용합니다. 자료에 따라 1.1의 LZMA2보다 파일이 커질 수 있습니다. 분할, 암호 설정, ZIP64 등은 호환 모드로 처리하며 소요 시간이 달라집니다.

## Windows 기본 앱 선택

오른쪽 위 **설정**에서 다음 두 방법을 사용할 수 있습니다.

- **반디집으로 열리는 형식** — 현재 반디집으로 열리는 지원 형식만 자동으로 체크합니다. 제외할 항목을 해제한 뒤 **선택한 N개 변경 안내 시작**을 누르세요. 이미 모아집이거나 다른 앱에 연결된 형식은 선택 대상에 포함되지 않습니다.
- **다른 확장자 선택** — **전체 형식 등록 및 설정**을 누르세요. 등록한 후에는 **전체 N개 형식 설정**으로 표시됩니다.

Windows가 기본 앱을 직접 관리합니다. Windows 설정에서 해당 확장자를 열어 모아집을 선택하고 **기본값 설정**을 누르세요. 모아집은 2초마다 실제 기본 앱을 다시 확인합니다. 지원되는 Windows 설정 화면에서는 다음 확장자의 선택 창을 여는 데 도움을 줍니다. 자동으로 열리지 않으면 표시된 확장자를 직접 누르세요. **항상 위에 표시**를 켜면 변경할 목록과 남은 개수를 보면서 진행할 수 있습니다.

모아집은 현재 사용자에게만 연결 후보로 등록됩니다. 등록만으로 다른 앱의 기본 연결은 바뀌지 않습니다. 폴더를 옮겼다면 **전체 형식 등록 갱신 및 설정**을 누르세요. 삭제할 때는 Windows에서 다른 기본 앱을 고른 뒤 **등록 해제**를 누릅니다. [Microsoft 기본 앱 변경 안내](https://support.microsoft.com/en-us/windows/apps/change-default-apps-in-windows)

![모아집 설정 화면](docs/settings.png)

## 자주 쓰는 기능

| 할 일 | 사용 방법 |
|---|---|
| 압축 파일 열기 | 파일을 놓거나 Ctrl+O를 누릅니다. 여러 개를 고르면 일괄 풀기가 열립니다. |
| 필요한 파일만 풀기 | Ctrl+F로 찾고 항목을 선택한 뒤 Ctrl+Enter를 누릅니다. 선택이 없으면 표시된 전체 결과를 풉니다. |
| 폴더별로 보기 | 폴더를 더블 클릭해 그 경로를 검색합니다. Esc로 검색을 해제합니다. |
| 미리 보기 | 이미지 또는 텍스트를 더블 클릭합니다. 텍스트는 1 MiB, 이미지는 16 MiB와 4천만 화소까지 지원합니다. |
| 압축 만들기 | Ctrl+N을 누르고 파일이나 폴더를 놓습니다. ZIP, 7Z, MOA 중 하나를 고르고 압축 수준과 분할 크기를 선택합니다. |
| 분할 압축 풀기 | 같은 이름의 조각을 한 폴더에 모으고 `.zip.001`, `.7z.001` 또는 `.moa.001`을 엽니다. |
| 손상 확인 | 첫 화면의 무결성 검사에서 파일을 여러 개 선택할 수 있습니다. 결과는 작업 기록에 표시됩니다. |
| 작업 취소 | 진행 화면에서 Esc를 누릅니다. 이미 완료한 일괄 작업 결과는 유지합니다. |
| 탐색기 연동 | 설정에서 우클릭 메뉴를 켭니다. Windows 11에서는 ‘더 많은 옵션 표시’에 나타날 수 있습니다. 앱을 옮기거나 삭제하기 전에 꺼 주세요. |

![압축 파일에서 항목 검색 및 선택](docs/browse.png)

### 저장 동작

- 압축은 원본 옆에 새 이름을 제안합니다. 같은 이름을 직접 지정하면 기존 파일을 보존하고 중단합니다.
- 풀기 기본 위치는 압축 파일 옆입니다. 일괄 풀기에서는 첫 번째 파일의 폴더가 공통 기본 경로입니다. 화면에서 변경할 수 있습니다.
- 자동 폴더 정리를 켜면 최상위 항목이 한 개일 때 그대로 꺼내고, 여러 개일 때 파일명으로 묶습니다. 꺼 두면 항상 새 폴더를 만듭니다. 이름이 겹치면 (2), (3) 순서로 구분합니다.
- `.tar.gz`, `.tgz`, `.tar.xz` 등은 ‘TAR까지 풀기’로 두 단계를 한 번에 처리합니다. 이때 임시 TAR와 최종 결과를 함께 저장할 공간이 필요합니다. 파일 목록과 무결성 검사는 바깥쪽 압축 파일 기준입니다.
- 작업 기록과 입력한 암호는 창을 닫으면 사라집니다. 기본 앱, 시작 프로그램, 반디집 설정은 자동으로 바뀌지 않습니다.

### 지원 범위

AES-256을 사용하려면 ZIP 또는 7Z에서 암호 설정을 켜세요. MOA에는 암호 기능이 없습니다. ZIP 암호에는 인쇄 가능한 ASCII 문자를 사용하며 파일명은 보입니다. 7Z는 한글 암호를 사용할 수 있고 파일명도 암호화합니다. 분할 크기는 1024 단위이며 ZIP 분할은 7-Zip 방식인 `.zip.001`을 사용합니다.

MOA·ZIP·7Z·RAR·TAR·GZ·XZ·BZ2·ZST·LZMA·LZIP 등을 읽습니다. Windows에 해당 기능이 있으면 CAB, ISO 9660, AR, DEB, CPIO, XAR, LHA, LZH, RPM도 표시합니다. Windows 버전과 내부 압축 방식에 따라 지원 범위가 달라집니다. 1.1에서 제공하던 WIM, UDF, ARJ, CHM은 이 버전에서 제외했습니다. 기존 압축 파일의 직접 편집, 손상 복구, RAR 생성, ALZ·EGG, 분할 RAR 및 `.z01` 묶음은 지원 대상에서 제외했습니다. 파일 시스템 링크, 윈도우 예약 이름, 상위 폴더 탈출, 중복 경로 및 깊이 512단계를 넘는 항목은 차단합니다. 무결성 검사는 형식에 내장된 검사를 사용하며, 별도 악성코드 검사는 제공하지 않습니다.

### 명령줄

같은 `MoaZip.exe`로 아래 명령을 실행하면 창을 띄우지 않습니다. Windows PowerShell에서 작업이 끝날 때까지 기다리며 출력을 확인하려면 명령 끝에 `| Out-Host`를 붙이세요.

```powershell
.\MoaZip.exe a "공유.7z" "D:\사진"
.\MoaZip.exe a "백업.moa" "D:\자료"
.\MoaZip.exe a -mx=9 -v100m "보관.moa" "D:\자료"
.\MoaZip.exe l "공유.7z"
.\MoaZip.exe t "보관.moa.001"
.\MoaZip.exe x "백업.moa" "-oD:\복원"
```

`a`는 새 파일을 만들고 `x`는 지정한 위치에 압축 파일 이름으로 새 폴더를 만듭니다. `-mx=0/1/5/9`는 각각 저장만·빠르게·표준·최대 압축입니다. 7Z와 MOA의 초고속은 수준 지정을 생략하거나 `--turbo`를 사용합니다. `-p`는 콘솔에서 암호를 받습니다. 전체 옵션은 `.\MoaZip.exe --help`로 확인하세요. 7-Zip의 모든 명령을 지원하지는 않습니다.

아래 인수는 앱 창을 열어 작업을 시작합니다. 자동 풀기는 현재 경로에 있는 파일을 덮어쓰지 않습니다.

```powershell
.\MoaZip.exe --open "D:\자료\설계.zip"
.\MoaZip.exe --pack "D:\문서" "D:\보고서.pdf"
.\MoaZip.exe --extract "D:\자료\원본.7z"
.\MoaZip.exe --test "D:\자료\문서.zip" "D:\자료\기록.7z"
```

## 개발과 검증

Windows x64에서는 .NET 10 SDK, Python 3.10 이상, curl을 준비한 뒤 PowerShell에서 `python build.py --test`를 실행합니다. Windows 실행 파일을 호출할 수 있는 WSL에서는 다음 명령을 사용합니다.

```sh
python3 build.py --test
```

처음 빌드할 때 [빌드 스크립트](native/build_native.py)가 LLVM-MinGW와 코덱 소스를 `.build/`에 내려받고 SHA-256을 확인합니다. 빌드와 검증이 끝나면 `dist/MoaZip.exe`와 버전별 ZIP이 생깁니다. `dotnet build src -c Release`는 호환 경로를 테스트할 수 있는 관리 코드 앱까지만 만듭니다.

- [구조와 설계](docs/design.md) · [버전별 성능](benchmarks/1.3.0.md) · [1.2와 7-Zip 비교](benchmarks/7z.md) · [1.0과 반디집 비교](benchmarks/README.md)
- [압축 엔진 검사](tests/Program.cs) · [WPF 화면 검사](ui-tests/Program.cs) · [독립된 형식 검증](tests/archive_cases.py)
- [libdeflate](https://github.com/ebiggers/libdeflate), [Zstandard](https://github.com/facebook/zstd), [XZ Utils의 liblzma](https://tukaani.org/xz/)에서 사용하는 압축·해제 코드는 실행 파일에 정적으로 연결합니다. 7-Zip 실행 파일이나 7z.dll을 호출하지 않습니다.
- [SharpCompress](https://github.com/adamhathcock/sharpcompress), [SharpZipLib](https://github.com/icsharpcode/SharpZipLib), [ZstdSharp](https://github.com/oleg-st/ZstdSharp)를 비롯한 관리 코드 어셈블리는 각각 필요할 때 EXE 리소스에서 메모리로 읽습니다. 버전은 [패키지 잠금 파일](src/packages.lock.json)에 기록합니다. MOA v2에는 Windows XPRESS Huffman을 사용합니다.

### WSL에서 SDK를 작업 폴더에만 두는 방법

개발용 SDK가 없다면 이 프로젝트를 빌드할 때 사용한 다음 절차로 준비할 수 있습니다. 이미 만들어진 Windows 앱을 실행할 때는 필요하지 않습니다.

```sh
mkdir -p .build
curl -fsSL https://dot.net/v1/dotnet-install.sh -o .build/dotnet-install.sh
bash .build/dotnet-install.sh --version 10.0.405 --install-dir "$PWD/.build/dotnet" --no-path
python3 build.py --test
```
