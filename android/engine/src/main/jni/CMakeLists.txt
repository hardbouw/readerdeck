# The JNI bridge to PDFium. PDFIUM_DIR is passed by Gradle and points at
# android/ThirdParty/pdfium-<variant>. CMake, not ndk-build: ndk-build can't build in a
# folder whose path has a space (the repo lives in "Coding Projects").
cmake_minimum_required(VERSION 3.22.1)
project(readerdeck_jni C)

add_library(pdfium SHARED IMPORTED)
set_target_properties(pdfium PROPERTIES IMPORTED_LOCATION "${PDFIUM_DIR}/lib/libpdfium.so")

add_library(readerdeck_jni SHARED pdfium_jni.c)
set_property(TARGET readerdeck_jni PROPERTY C_STANDARD 11)
target_include_directories(readerdeck_jni PRIVATE "${PDFIUM_DIR}/include")
target_compile_options(readerdeck_jni PRIVATE -Wall -Werror -Wno-unused-parameter)
target_link_libraries(readerdeck_jni pdfium jnigraphics dl log)
