cmake_minimum_required(VERSION 3.24)
project(SE2VKNgx LANGUAGES C CXX)

set(THIRD_PARTY ${CMAKE_CURRENT_SOURCE_DIR}/../../third_party)
set(DLSS_SDK ${THIRD_PARTY}/DLSS CACHE PATH "NVIDIA/DLSS checkout (include/ and lib/)")
set(VULKAN_HEADERS ${THIRD_PARTY}/Vulkan-Headers CACHE PATH "KhronosGroup/Vulkan-Headers checkout")

add_library(SE2VKNgx SHARED se2vk_ngx.cpp se2vk_ngx.h)
target_compile_features(SE2VKNgx PRIVATE cxx_std_17)
target_compile_definitions(SE2VKNgx PRIVATE SE2VKNGX_BUILD)
target_include_directories(SE2VKNgx PRIVATE ${DLSS_SDK}/include ${VULKAN_HEADERS}/include)

if(WIN32)
    target_compile_definitions(SE2VKNgx PRIVATE VK_USE_PLATFORM_WIN32_KHR NOMINMAX WIN32_LEAN_AND_MEAN)
    target_compile_options(SE2VKNgx PRIVATE /W4 /permissive-)
    set_property(TARGET SE2VKNgx PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>DLL")
    target_link_libraries(SE2VKNgx PRIVATE
        $<IF:$<CONFIG:Debug>,${DLSS_SDK}/lib/Windows_x86_64/x64/nvsdk_ngx_d_dbg.lib,${DLSS_SDK}/lib/Windows_x86_64/x64/nvsdk_ngx_d.lib>)
else()
    set_target_properties(SE2VKNgx PROPERTIES CXX_VISIBILITY_PRESET hidden POSITION_INDEPENDENT_CODE ON)
    target_compile_options(SE2VKNgx PRIVATE -Wall -Wextra -Wno-missing-field-initializers)
    target_link_libraries(SE2VKNgx PRIVATE ${DLSS_SDK}/lib/Linux_x86_64/libnvsdk_ngx.a dl pthread)
    # Same as the Linux NvNgxWrapper: NGX's own symbols stay out of the export table, and the C++ runtime is static.
    target_link_options(SE2VKNgx PRIVATE -Wl,--exclude-libs,ALL -Wl,--no-undefined -Wl,-z,defs -static-libstdc++ -static-libgcc)

    add_executable(se2vk_ngx_smoke tests/se2vk_ngx_smoke.c)
    target_include_directories(se2vk_ngx_smoke PRIVATE ${CMAKE_CURRENT_SOURCE_DIR} ${VULKAN_HEADERS}/include)
    target_link_libraries(se2vk_ngx_smoke PRIVATE dl m)
endif()

# Lands next to SE2VK.dll so DllImport finds it.
set_target_properties(SE2VKNgx PROPERTIES RUNTIME_OUTPUT_DIRECTORY ${CMAKE_CURRENT_SOURCE_DIR}/../../bin/$<CONFIG>
    LIBRARY_OUTPUT_DIRECTORY ${CMAKE_CURRENT_SOURCE_DIR}/../../bin/$<CONFIG>)
