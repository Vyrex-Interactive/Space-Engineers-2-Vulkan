cmake_minimum_required(VERSION 3.21)
project(SE2VKFfx CXX)

# FFX_SDK: FidelityFX SDK v1.1.4 checkout. FFX_PERMUTATIONS: the VK shader permutation headers made by FidelityFX_SC.
# build-linux.sh provides both.
set(FFX_SDK "" CACHE PATH "FidelityFX SDK root")
set(FFX_PERMUTATIONS "" CACHE PATH "Generated FSR3 upscaler VK permutation headers")
set(VULKAN_HEADERS ${CMAKE_CURRENT_SOURCE_DIR}/../../third_party/Vulkan-Headers CACHE PATH "KhronosGroup/Vulkan-Headers checkout")

set(CMAKE_CXX_STANDARD 17)
set(S ${FFX_SDK}/sdk)
add_library(SE2VKFfx SHARED
    se2vk_ffx.cpp
    ${S}/src/backends/vk/ffx_vk.cpp
    ${S}/src/backends/shared/ffx_shader_blobs.cpp
    ${S}/src/backends/shared/blob_accessors/ffx_fsr3upscaler_shaderblobs.cpp
    ${S}/src/components/fsr3upscaler/ffx_fsr3upscaler.cpp
    ${S}/src/shared/ffx_assert.cpp
    ${S}/src/shared/ffx_breadcrumbs_list.cpp
    ${S}/src/shared/ffx_message.cpp
    ${S}/src/shared/ffx_object_management.cpp)
target_include_directories(SE2VKFfx PRIVATE
    ${S}/include ${S}/include/FidelityFX/gpu ${S}/src/components ${S}/src/shared ${S}/src/backends/shared
    ${FFX_SDK}/ffx-api/include ${FFX_PERMUTATIONS} ${VULKAN_HEADERS}/include)
target_compile_definitions(SE2VKFfx PRIVATE FFX_FSR3UPSCALER FFX_GCC _GNU_SOURCE)
target_compile_options(SE2VKFfx PRIVATE -include ${CMAKE_CURRENT_SOURCE_DIR}/linux_compat.h -fvisibility=hidden
    -Wno-narrowing -Wno-unused-result)
target_link_libraries(SE2VKFfx PRIVATE vulkan -static-libstdc++ -static-libgcc -Wl,--exclude-libs,ALL)
set_target_properties(SE2VKFfx PROPERTIES PREFIX "lib" OUTPUT_NAME SE2VKFfx)

add_executable(se2vk_ffx_smoke tests/se2vk_ffx_smoke.cpp)
target_include_directories(se2vk_ffx_smoke PRIVATE ${VULKAN_HEADERS}/include)
target_link_libraries(se2vk_ffx_smoke PRIVATE SE2VKFfx vulkan)
