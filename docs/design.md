# 설치된 반디집과 모아집 설계 비교

## 확인한 범위

이 PC의 `C:\Program Files\Bandizip\Bandizip.exe` 파일 버전과 제품 버전은 모두 **7.45.0.1**이었다. 설치 폴더, 한국어 UI 문자열, 공개 도움말을 확인하고 설치된 콘솔 프로그램으로 같은 입력을 압축했다. 비공개 소스 코드나 실제 모듈별 메모리 사용량은 확인할 수 없었다. 파일이 설치되어 있다는 사실만으로 실행 시 로드 여부나 병목을 단정할 수 없다.

| 설치 폴더에서 확인한 구성 | 모아집에서 선택한 구성 |
|---|---|
| `Bandizip.exe`, `bz.exe`, `Arkview.x64.exe` | 한 실행 파일이 창, 경로 인수 처리, 텍스트·이미지 미리 보기를 담당한다. |
| `ark.x64.dll`, `ark.x86.dll`, 관련 LGPL 모듈 | Win64 엔진, WPF 화면, 호환 코덱과 명령줄 기능을 실행 파일에 넣었다. MOA v2는 Windows 압축 API로 읽는다. 프로그램 안에서 압축하며 암호는 별도로 입력받는다. |
| `bdzshl.*`, `data/bzshell.*` | 사용자가 원할 때만 현재 계정의 탐색기 메뉴를 등록한다. 별도 셸 확장 DLL이나 기본 연결 변경이 필요 없다. |
| `Updater.exe`, `data/webview.x86.dll`, `data/WebView2.x64.dll`, 다국어 리소스 | 한국어 UI와 앱 내부 벡터 그래픽으로 구성했다. 광고, 웹 화면, 자동 업데이트 및 상주 프로그램을 포함하지 않는다. 엔진 업데이트는 새 버전으로 교체해야 한다. |

## 작업 흐름을 어떻게 바꿨는가

[반디집의 기본 풀기 절차](https://kr.bandisoft.com/bandizip/help/how-to-unzip/)에는 목적지 선택과 완료 창을 거치는 흐름이 있고, 탐색기 단축 메뉴도 제공한다. [알아서 풀기](https://kr.bandisoft.com/bandizip/help/auto_dest/)의 자동 폴더 선택과 [끌어 놓아 압축하기](https://kr.bandisoft.com/bandizip/help/how-to-zip/)의 편의는 유지했다. 다음은 모아집에서 정한 동작이다.

| 사용 중 겪을 수 있는 불편 | 구현과 확인 방법 |
|---|---|
| 같은 폴더를 반복해서 선택하거나 완료 창을 닫아야 함 | 원본 옆의 경로를 편집 가능한 칸에 표시한다. Ctrl+Enter로 실행하고 하단 상태 줄에서 결과 위치를 연다. |
| 항목이 많은 압축 파일에서 원하는 파일을 찾기 어려움 | 목록을 화면에 필요한 행 중심으로 렌더링한다. 전체 상대 경로에서 검색하며, 폴더 선택은 하위 항목을 포함한다. |
| 압축을 풀기 전 문서 내용을 확인하기 번거로움 | 한 항목만 크기 제한이 있는 메모리 스트림으로 읽는다. 미리 보기에서 파일을 실행하지 않는다. |
| 같은 이름을 덮어쓰거나 불완전한 파일을 결과로 오인함 | 새 압축 파일은 임시 파일에, 풀기는 목적지 볼륨의 임시 폴더에 기록한다. 검증 후 이름을 바꾸며, 실패하거나 취소하면 중간 결과를 지운다. |
| 분할 과정에서 원본 크기만큼 별도 압축 파일이 생김 | 쓰기 위치를 이동할 수 있는 분할 스트림에 직접 기록한다. 작업을 마친 뒤 표준 분할 ZIP은 끝의 `.zip`을, EGG와 번호 분할은 첫 파일을 마지막에 공개한다. |
| 이중 확장자 TAR를 두 번 풀고 중간 파일을 지워야 함 | 알려진 TAR 압축 형식에서 이 과정을 한 번에 실행한다. 두 번째 단계가 실패하면 중간 TAR도 정리한다. |
| 구형 한글 ZIP에서 파일명이 깨짐 | 새 ZIP에는 UTF-8을 사용한다. 기존 파일의 UTF-8 표시와 Unicode Path 필드, CP949 등을 확인한다. 이름과 미리 보기 본문의 문자 인코딩을 각각 바꿀 수 있다. |
| 여러 작업 중 일부가 실패하면 대상을 찾기 어려움 | 파일별 완료·실패 결과와 경로를 세션에만 보관한다. 일괄 처리 중 오류가 난 파일과 이미 처리한 파일을 구분한다. |

## 단일 실행 파일의 실행 경로

[Windows 진입점](../native/main.cpp)은 `a`, `x`, `t`, `l`을 직접 처리한다. 화면이나 추가 기능이 필요한 경우 [데스크톱 호스트](../native/desktop.cpp)가 실행 파일의 압축된 WPF 리소스를 메모리로 읽고 .NET Framework 4.8을 시작한다. [화면의 호출부](../src/Core/Accelerated.cs)도 같은 엔진을 사용한다. 진행률, 취소 신호와 선택한 항목 번호를 전달하고 대화상자를 계속 사용할 수 있다.

첫 화면을 열 때 [파일 목록, 작업 기록, 진행 화면](../src/DeferredViews.cs)은 각각 처음 표시할 때까지 생성을 미룬다. 한 번 연 화면은 탭을 옮겨도 유지된다. [호환 코덱](../src/Bootstrap.cs)도 개별 리소스로 압축해 두고 처음 요청된 어셈블리만 메모리에 읽어 둔다.

[작업 처리](../native/engine.cpp)는 CPU 수와 블록 크기, 압축 수준에 따라 동시 작업 수를 제한한다. 읽기와 압축을 여러 스레드에서 처리하고 입력 순서대로 저장한다. [파일 기록](../native/files.cpp)은 작은 쓰기를 모으고 방금 기록한 내용을 다시 읽어 CRC-32를 대조한다. [임시 출력 관리](../native/stage.cpp)는 원본의 인터넷 영역 정보를 전달하고 작업 성공 후 같은 볼륨에서 이름을 바꾼다. 기록이 실패하거나 작업이 취소되면 임시 파일을 제거한다.

- [7Z](../native/seven.cpp)와 [ZIP](../native/zip.cpp)은 큰 파일의 Deflate 스트림을 512 KiB 구간으로 나눈다. 구간 끝의 빈 저장 블록은 표준 해제기가 지나갈 수 있다. 병렬로 복원할 때는 각 구간의 입력과 출력 길이를 확인하고 원래 순서대로 결합한 CRC-32를 검사한다.
- 7Z 최대 압축에서 모든 파일이 16 MiB 이하면 작은 파일을 512 KiB까지 모으고 이보다 큰 파일은 독립적인 그룹으로 처리한다. 각 그룹에 LZMA를 적용해 더 작아질 때만 압축한다. 16 MiB를 넘는 파일이 있으면 전체를 파일별 Deflate 또는 원본 저장으로 처리한다. 7Z 목록도 크기가 줄면 LZMA로 압축한다.
- [기존 7Z](../native/solid.cpp)의 압축된 목록과 LZMA·LZMA2 스트림을 읽는다. 솔리드 그룹의 총 원본 크기가 24 MiB를 넘거나 압축 크기까지 더해 32 MiB를 넘으면 복원한 전체 데이터를 메모리에 남기지 않는다. 독립적인 그룹과 LZMA2의 사전 초기화 구간은 메모리 한도 안에서 병렬로 읽는다. 사전을 계속 유지해야 하는 큰 스트림은 입력 256 KiB와 출력 1 MiB 버퍼를 쓴다. 그룹을 병렬로 풀지 못할 때는 출력 버퍼 두 개를 번갈아 사용해 저장과 검증 중에 다음 구간을 복원한다. 사전 메모리는 별도다.
- 큰 파일 하나가 대부분을 차지하고 블록 경계가 파일과 맞으면 각 작업이 Windows의 `OVERLAPPED` 입출력으로 제 위치에 쓰고 같은 범위를 다시 읽어 검증한다. ZIP과 7Z의 파일 CRC는 마지막에 원래 순서대로 합쳐 대조한다. 미리 보기와 공유 블록의 부분 복원은 순서를 지켜 전달한다.
- [MOA](moa-format.md)는 파일별 블록과 기존 공유 블록을 모두 열 수 있다. 중복된 데이터를 저장할 때는 앞선 블록과 실제 저장 바이트를 대조한다.
- [반복 필드 검색](../native/records.c)은 숫자와 16진수가 반복되는 로그·표에서 동일한 문자열을 찾고 원본 바이트를 대조한다. 구간을 충분히 찾지 못하거나 CPU가 SSE4.2를 지원하지 않으면 일반 압축기를 쓴다. 인코딩 결과는 표준 Deflate, Zstandard 또는 [LZMA](../native/lzma_fields.c) 스트림이다.
- [빌드 스크립트](../native/build_native.py)는 버전을 고정한 libdeflate의 출력 코드에 후속 구간이 있다는 표시를 추가한다. Zstandard와 XZ Utils의 LZMA 인코더·디코더를 함께 정적으로 연결한다. 빌드용 압축 도구는 배포 파일에 포함되지 않는다.

## 호환 경로

암호, 분할, ZIP64, 일반 경로로 읽을 수 없는 코덱 조합 등에는 관리 코드 경로를 사용한다. `engine/`의 MoaEngine은 7Z 초고속과 [MOA](moa-format.md)의 생성, 검사, 임의 위치 읽기를 담당한다. `VerifiedOutput.cs`는 임시 출력 스트림의 연속 쓰기 구간마다 다시 읽은 내용과 CRC를 비교한다. `src/Console/`은 같은 실행 파일에서 화면 없이 핵심 기능을 호출한다. `src/Associations.cs`는 현재 사용자의 Windows 기본 앱 후보 등록과 설정 열기를 처리한다.

`src/Core/Native.cs`는 Windows 긴 경로를 처리한다. `PackSeven.cs`는 일반 7Z와 암호화 작성을 담당한다. `Pack.cs`와 `PackVolumes.cs`가 생성과 분할을, `ReadNative.cs`와 `ReadVolumes.cs`가 형식 탐지 및 읽기를 담당한다. `Read.cs`가 경로 유효성과 선택 항목을 처리하고 `ReadStage.cs`가 결과를 게시한다. `Jobs.cs`는 취소, 진행률, 오류와 암호 재입력을 처리한다. WPF 화면과 압축 기능은 분리되어 있다.

## 1.4의 Windows 연동과 추가 형식

[버전 리소스 생성](../native/build_native.py)에서 입력 코드 페이지를 UTF-8로 지정한다. [빌드 검사](../build.py)가 완성된 EXE의 파일 설명과 제품명을 Windows API를 통해 다시 읽는다. [기본 앱 등록](../src/Associations.cs)은 현재 사용자 계정에만 적용한다. [확장자 선택기](../src/FileTypePicker.cs)는 현재 연결과 무관하게 동작한다. [Windows 설정 이동](../src/DefaultChooser.cs)은 대상 확장자 행을 화면에 보이게 한 후 선택창까지만 연다. 기존 반디집 연결의 변경 안내는 실제 기본 앱이 변경된 경우에만 다음 항목으로 넘어간다.

[조각 이름 처리](../src/Core/VolumeNames.cs)는 어느 조각에서 시작해도 같은 묶음의 기준 파일을 구한다. 일괄 작업은 같은 묶음에서 선택한 가장 뒤쪽의 조각도 실제로 존재하는지 확인한다. [분할 스트림](../src/Core/ReadVolumes.cs)은 파일별 구간을 가상으로 연결한다. [ZIP 처리](../src/Core/ZipVolumes.cs)는 중앙 디렉터리의 디스크별 상대 위치를 가상 스트림의 위치로 변환한다. [표준 분할 출력](../src/Core/SpannedOutput.cs)은 각 항목이 시작하는 디스크와 위치를 기록해 실제 조각에 맞는 디렉터리를 만든다.

[EGG](../src/Core/EggReader.cs)는 이전·다음 조각의 ID가 서로 일치하는지 검사한다. [ALZ](../src/Core/AlzReader.cs)는 고유한 분할 표시와 [변형 BZip2](../src/Core/AlzBzip.cs)를 처리한다. 두 형식은 [블록 단위 읽기와 검증](../src/Core/BlockArchive.cs)을 공유한다. AZO 등에는 [EggDotNet](https://github.com/akolman/EggDotNet)을, LEA에는 [LEA.NET](https://github.com/hsheric0210/LEA.NET)을 사용한다. [새 EGG 생성](../src/Core/PackEgg.cs)은 UTF-8 이름과 저장 또는 Deflate 블록을 사용한다.

[파일명과 텍스트 처리](../src/Core/ArchiveText.cs)는 문자표를 바꿀 때 잘못된 바이트를 대체 문자로 조용히 넘기지 않는다. ZIP의 Unicode Path 필드는 원래 이름의 CRC가 맞을 때 사용한다. 사용자가 선택한 문자 인코딩으로 목록을 다시 읽은 뒤 검사, 미리 보기, 선택 풀기에도 같은 설정을 전달한다. 경로 검사는 최종 해석한 이름에 적용한다.

추가 형식에는 [Lhasa](https://github.com/fragglet/lhasa), [RHash](https://github.com/rhash/RHash), [ZPAQ](https://github.com/zpaq/zpaq), [libmspack](https://github.com/kyz/libmspack)을 정적으로 연결한다. [ACE 해제기](../src/Core/AceDecoder.cs)는 [acefile](acefile.txt)을 참고했다. [디스크 이미지](../src/Core/DiscArchive.cs)는 [DiscUtils](https://github.com/DiscUtils/DiscUtils)를 사용하며 [LZMS 리소스](../src/Core/WimResources.cs)는 [Windows 압축 API](https://learn.microsoft.com/en-us/windows/win32/cmpapi/using-the-compression-api)로 푼다.

## 측정과 제한

[측정 절차와 원자료](../benchmarks/README.md)는 이 컴퓨터의 반디집 7.45.0.1 콘솔과 모아집 압축 함수를 별도 프로세스로 실행한 결과다. 합성 자료 1,004개를 ZIP 레벨 5로 압축한 예열 후 3회 중앙값은 각각 452ms와 298ms였다. 예열 순서를 바꾸면 442ms와 271ms였다. 프로그램 창을 띄우는 시간, 다른 형식, 대용량 동영상, 모든 하드웨어의 성능은 이 실험에서 비교하지 않았다.

1.0.0 검증은 Windows x64 빌드 26300에서 진행했다. 해당 버전의 압축 엔진 테스트 22개와 화면 테스트 13개가 통과했다. 별도로 Windows에서 `MoaZip.exe --extract`를 실행해 .NET이 만든 ZIP을 풀고 종료했다. 사용자 계정의 탐색기 메뉴를 실제로 등록하지 않았으므로 개별 탐색기 환경의 메뉴 배치와 표시는 검증 범위에 포함되지 않는다.

1.1.0의 [7Z·MOA 비교](https://github.com/moonpina2-dot/MoaZip/blob/v1.1.0/benchmarks/7z.md)에는 7-Zip 기본 설정과 빠른 설정을 모두 포함했다. 기본 앱 등록과 설정 호출은 별도 테스트 키와 대체 실행 함수를 사용해 검증했다.

1.2.0은 실행 파일 한 개로 배포한다. [성능 측정과 검증 기록](../benchmarks/7z.md)에 새 코덱의 차이를 기록했다. Windows 기본 앱 안내는 현재 연결의 소유자를 조회해 사용자가 고른 항목만 추적한다. 윈도우 설정의 선택 항목을 찾지 못하면 확장자를 표시해 직접 선택할 수 있게 한다.

1.3.0의 [버전별 비교](../benchmarks/1.3.0.md)에는 1.1이 만든 기존 압축 파일을 세 버전으로 읽는 실험도 포함했다. 엔진 검사와 WPF 검사는 관리 코드와 단일 실행 파일 호스트 양쪽에서 실행한다. [별도의 파일 형식 검사](../tests/archive_cases.py)에서는 압축된 7Z 헤더, 큰 솔리드 스트림, ZIP 데이터 설명자, 손상된 파일의 정리와 독립 해제기 호환성을 검증한다.

1.4.0의 [형식별 지원 범위와 검증 기록](compatibility.md)은 내부 회귀 검사, 별도 프로그램과의 비교 및 실제 Windows 설정 확인을 구분한다.
