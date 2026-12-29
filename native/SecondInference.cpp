// SPDX-License-Identifier: AGPL-3.0-only
// Pix2Text-MFR 1.5 独立识别模块。仅接受内存中的图片，并从本地加载作者发布的两张计算图。
#include <algorithm>
#include <array>
#include <cmath>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <thread>
#include <utility>
#include <onnxruntime_cxx_api.h>

namespace {
// 编号取自该版 generation_config.json。起始编号和字典大小与 TeXlet 不同。
constexpr int Side = 384, Vocab = 1868, Limit = 1024;
constexpr int Start = 1, End = 2;
constexpr const char* ImageIn[] = {"pixel_values"};
constexpr const char* ImageOut[] = {"last_hidden_state"};
constexpr const char* DecodeIn[] = {"input_ids", "encoder_hidden_states"};
constexpr const char* DecodeOut[] = {"logits"};

// 只在输出尾部发生长时间的精确循环时中断，不把正常的重复数字或上下标当成异常。
bool repeated(const int* ids, int size) {
    for (int period = 1; period <= 16; ++period) {
        const int span = period == 1 ? 32 : std::max(96, period * 16);
        if (size >= span && std::equal(ids + size - span, ids + size - period,
                                       ids + size - span + period)) return true;
    }
    return false;
}

// 将中文错误文本稳定地传回 C#，保留终止符并避免在 UTF-8 多字节字符中间截断。
void errorText(char* target, int length, const char* text) noexcept {
    if (!target || length <= 0) return;
    size_t n = std::min(static_cast<size_t>(length - 1), std::strlen(text));
    while (n && (static_cast<unsigned char>(text[n]) & 0xc0) == 0x80) --n;
    std::memcpy(target, text, n);
    target[n] = '\0';
}

// 限制可同时占用的 CPU 线程数量，空闲时不做忙等待。解码过程的动态形状不缓存内存布局。
Ort::SessionOptions options(bool decoder) {
    Ort::SessionOptions opt;
    opt.SetIntraOpNumThreads(static_cast<int>(std::clamp(std::thread::hardware_concurrency(), 1u, 4u)));
    opt.SetExecutionMode(ORT_SEQUENTIAL);
    opt.SetGraphOptimizationLevel(ORT_ENABLE_ALL);
    opt.AddConfigEntry("session.intra_op.allow_spinning", "0");
    if (decoder) opt.DisableMemPattern();
    return opt;
}

// 计算图只载入一次。模型输入、输出以及生成序列均属于单次调用。
struct Model {
    const std::filesystem::path path;
    Ort::Env env{ORT_LOGGING_LEVEL_ERROR, "Pix2Text-MFR"};
    Ort::Session encoder, decoder;
    explicit Model(const std::filesystem::path& directory)
        : path(directory),
          encoder(env, (path / L"encoder_model.onnx").c_str(), options(false)),
          decoder(env, (path / L"decoder_model.onnx").c_str(), options(true)) {}

    int read(const float* rgb, int* out, int capacity) {
        // 按 NCHW 读取标准化后的三通道输入。识别一条公式只需要执行一次视觉编码器。
        const auto memory = Ort::MemoryInfo::CreateCpu(OrtArenaAllocator, OrtMemTypeDefault);
        const Ort::RunOptions run{nullptr};
        constexpr int64_t shape[] = {1, 3, Side, Side};
        auto image = Ort::Value::CreateTensor<float>(memory, const_cast<float*>(rgb),
                                                     3 * Side * Side, shape, 4);
        auto states = encoder.Run(run, ImageIn, &image, 1, ImageOut, 1);
        Ort::Value inputs[] = {Ort::Value{nullptr}, std::move(states[0])};
        std::array<int64_t, Limit + 1> sequence{};
        sequence[0] = Start;
        int written = 0;

        // 作者的 1.5 解码器没有 KV 缓存，每一步都传入完整前缀，只读取最后位置的预测。
        const auto deadline=std::chrono::steady_clock::now()+std::chrono::seconds(9);
        for (int step = 0; step < Limit; ++step) {
            // 超时不提交部分答案，交给第一模型继续工作。
            if (std::chrono::steady_clock::now()>deadline) return -2;
            const int64_t dims[] = {1, step + 1};
            inputs[0] = Ort::Value::CreateTensor<int64_t>(memory, sequence.data(), step + 1, dims, 2);
            auto result = decoder.Run(run, DecodeIn, inputs, 2, DecodeOut, 1);
            const auto info = result[0].GetTensorTypeAndShapeInfo();
            if (info.GetElementType() != ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT ||
                info.GetElementCount() != static_cast<size_t>(step + 1) * Vocab)
                throw std::runtime_error("第二模型的输出与词表不相符。");
            const float* logits = result[0].GetTensorData<float>() + step * Vocab;
            const float* best = std::max_element(logits, logits + Vocab);
            if (!std::isfinite(*best)) throw std::runtime_error("第二模型的预测值异常。");
            const int id = static_cast<int>(best - logits);
            if (id == End) return written;
            if (id < 5) throw std::runtime_error("第二模型遇到无法转写的符号。");
            if (written >= capacity) return -2;
            sequence[step + 1] = id;
            out[written++] = id;
            if (repeated(out, written)) return -3;
        }
        // 只有读到结束词元时才能确定公式完整，达到上限时不交付截断结果。
        return -2;
    }
};

// 只在首次加载或模型目录发生变化时创建会话。锁不覆盖推理本身。
std::shared_ptr<Model> load(const wchar_t* folder) {
    static std::mutex mutex;
    static std::shared_ptr<Model> model;
    const auto path = std::filesystem::absolute(folder).lexically_normal();
    const std::lock_guard<std::mutex> lock(mutex);
    if (!model || model->path != path) model = std::make_shared<Model>(path);
    return model;
}
} // namespace

// 导出稳定的 C 接口，显式核对图像数组长度。所有失败都通过负值及错误缓冲区返回。
extern "C" __declspec(dllexport) int __cdecl RecognizeSecond(
    const wchar_t* folder, const float* rgb, int pixelCount, int* output, int capacity,
    char* error, int errorLength) noexcept {
    errorText(error, errorLength, "");
    try {
        if (!folder || !*folder || !rgb || pixelCount != 3 * Side * Side || !output || capacity <= 0)
            throw std::invalid_argument("第二模型的输入尺寸或输出缓冲区不正确。");
        const int result = load(folder)->read(rgb, output, capacity);
        if (result == -2) errorText(error, errorLength, "第二模型未能在长度上限内读完整条公式。");
        if (result == -3) errorText(error, errorLength, "第二模型连续输出重复符号，请重新框选公式。");
        return result;
    } catch (const std::exception& ex) {
        errorText(error, errorLength, ex.what());
    } catch (...) {
        errorText(error, errorLength, "第二模型未能完成本次识别。");
    }
    return -1;
}
