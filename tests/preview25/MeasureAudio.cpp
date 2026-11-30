#define NOMINMAX
#include <windows.h>
#include <audioclient.h>
#include <audioclientactivationparams.h>
#include <mmdeviceapi.h>
#include <wrl.h>
#include <algorithm>
#include <cmath>
#include <string>
#include <iostream>
#include <stdexcept>

using Microsoft::WRL::ComPtr;
using Microsoft::WRL::FtmBase;
using Microsoft::WRL::Make;
using Microsoft::WRL::RuntimeClass;
using Microsoft::WRL::RuntimeClassFlags;
using Microsoft::WRL::ClassicCom;

static void Check(HRESULT hr, const char* operation)
{
    if (FAILED(hr)) {
        std::cerr << operation << " HRESULT=0x" << std::hex << static_cast<unsigned long>(hr) << '\n';
        throw std::runtime_error(operation);
    }
}

class Activation final : public RuntimeClass<RuntimeClassFlags<ClassicCom>,
    IActivateAudioInterfaceCompletionHandler, FtmBase>
{
public:
    const HANDLE Done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    ComPtr<IAudioClient> Client;
    HRESULT Result = E_FAIL;

    ~Activation() { if (Done) CloseHandle(Done); }

    HRESULT STDMETHODCALLTYPE ActivateCompleted(IActivateAudioInterfaceAsyncOperation* operation) override
    {
        ComPtr<IUnknown> activated;
        HRESULT activationResult;
        Result = operation->GetActivateResult(&activationResult, &activated);
        if (SUCCEEDED(Result))
            Result = FAILED(activationResult) ? activationResult : activated.As(&Client);
        SetEvent(Done);
        return S_OK;
    }
};

static ComPtr<IAudioClient> ProcessClient(DWORD pid)
{
    auto completed = Make<Activation>();
    if (!completed || !completed->Done)
        throw std::runtime_error("Could not allocate activation event");
    AUDIOCLIENT_ACTIVATION_PARAMS params{};
    params.ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK;
    params.ProcessLoopbackParams.TargetProcessId = pid;
    params.ProcessLoopbackParams.ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE;
    PROPVARIANT properties{};
    properties.vt = VT_BLOB;
    properties.blob = { sizeof(params), reinterpret_cast<BYTE*>(&params) };
    ComPtr<IActivateAudioInterfaceAsyncOperation> operation;
    Check(ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, __uuidof(IAudioClient),
        &properties, completed.Get(), &operation), "ActivateAudioInterfaceAsync");
    if (WaitForSingleObject(completed->Done, 5000) != WAIT_OBJECT_0)
        throw std::runtime_error("Process loopback activation timed out");
    Check(completed->Result, "GetActivateResult");
    return completed->Client;
}

static ComPtr<IAudioClient> EndpointClient()
{
    ComPtr<IMMDeviceEnumerator> enumerator;
    Check(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator)),
        "Enumerate endpoint");
    ComPtr<IMMDevice> device;
    Check(enumerator->GetDefaultAudioEndpoint(eRender, eMultimedia, &device), "Default render endpoint");
    ComPtr<IAudioClient> client;
    Check(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, &client), "Activate render endpoint");
    return client;
}

int main(int argc, char** argv)
{
    if (argc != 4) {
        std::cerr << "Usage: MeasureAudio.exe PID|endpoint milliseconds toneHz (0 disables tone measurement)\n";
        return 2;
    }
    try {
        const bool endpoint = std::string(argv[1]) == "endpoint";
        DWORD pid = endpoint ? 0 : std::stoul(argv[1]);
        unsigned long ms = std::stoul(argv[2]);
        double tone = std::stod(argv[3]);
        if ((!endpoint && pid == 0) || ms < 250 || ms > 10000 || !std::isfinite(tone) || tone < 0 || tone >= 22050)
            throw std::runtime_error("Invalid PID, duration or tone frequency");
        Check(CoInitializeEx(nullptr, COINIT_MULTITHREADED), "Initialize COM");
        struct ComScope { ~ComScope() { CoUninitialize(); } } com;
        auto client = endpoint ? EndpointClient() : ProcessClient(pid);
        WAVEFORMATEX format{};
        format.wFormatTag = WAVE_FORMAT_PCM;
        format.nChannels = 2;
        format.nSamplesPerSec = 44100;
        format.wBitsPerSample = 16;
        format.nBlockAlign = format.nChannels * format.wBitsPerSample / 8;
        format.nAvgBytesPerSec = format.nSamplesPerSec * format.nBlockAlign;
        DWORD flags = AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
            AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        Check(client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 2000000, 0, &format, nullptr), "Initialize loopback");
        ComPtr<IAudioCaptureClient> capture;
        Check(client->GetService(IID_PPV_ARGS(&capture)), "Get capture service");
        Check(client->Start(), "Start loopback");

        unsigned long long frames = 0;
        unsigned packets = 0, discontinuities = 0;
        double peak = 0, squares = 0;
        double sinSum[2]{}, cosSum[2]{};
        const double omega = 6.28318530717958647692 * tone / format.nSamplesPerSec;
        const ULONGLONG start = GetTickCount64();
        while (GetTickCount64() - start < ms) {
            Sleep(8);
            UINT32 next;
            Check(capture->GetNextPacketSize(&next), "Read packet size");
            while (next > 0) {
                BYTE* bytes;
                UINT32 count;
                DWORD status;
                UINT64 devicePosition;
                Check(capture->GetBuffer(&bytes, &count, &status, &devicePosition, nullptr), "Read loopback packet");
                if (status & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY)
                    ++discontinuities;
                if (!(status & AUDCLNT_BUFFERFLAGS_SILENT)) {
                    const auto samples = reinterpret_cast<short*>(bytes);
                    for (UINT32 frame = 0; frame < count; ++frame) {
                        double phase = omega * (devicePosition + frame);
                        for (unsigned channel = 0; channel < 2; ++channel) {
                            double sample = samples[frame * 2 + channel] / 32768.0;
                            peak = std::max(peak, std::abs(sample));
                            squares += sample * sample;
                            if (tone > 0) {
                                sinSum[channel] += sample * std::sin(phase);
                                cosSum[channel] += sample * std::cos(phase);
                            }
                        }
                    }
                }
                frames += count;
                ++packets;
                Check(capture->ReleaseBuffer(count), "Release packet");
                Check(capture->GetNextPacketSize(&next), "Read packet size");
            }
        }
        Check(client->Stop(), "Stop loopback");
        const double rms = frames ? std::sqrt(squares / (frames * 2)) : 0;
        const double tonePeak = frames ? 2 * std::max(std::hypot(sinSum[0], cosSum[0]),
            std::hypot(sinSum[1], cosSum[1])) / frames : 0;
        std::cout << "{\"mode\":\"" << (endpoint ? "endpoint" : "process") << "\",\"pid\":" << pid
            << ",\"requestedMs\":" << ms << ",\"frames\":" << frames << ",\"packets\":" << packets
            << ",\"discontinuities\":" << discontinuities << ",\"peak\":" << peak
            << ",\"rms\":" << rms << ",\"toneHz\":" << tone << ",\"tonePeak\":" << tonePeak << "}\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
