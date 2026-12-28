import type { NextConfig } from "next";

const isStaticExport = process.env.DOCMIND_STATIC_EXPORT === "1";

const nextConfig: NextConfig = {
  output: isStaticExport
    ? "export"
    : process.env.DOCMIND_STANDALONE === "1"
      ? "standalone"
      : undefined,
  ...(isStaticExport
    ? { images: { unoptimized: true } }
    : { cacheComponents: true, partialPrefetching: true }),
  turbopack: {
    rules: {
      "*.css": {
        loaders: ["@tailwindcss/turbopack"],
        as: "*.css",
      },
    },
  },
};

export default nextConfig;
