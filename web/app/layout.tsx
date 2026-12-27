import type { Metadata } from "next";
import { UploadLifecycleGuard } from "@/components/workspace/UploadLifecycleGuard";
import "./globals.css";

export const metadata: Metadata = {
  title: "DocMind RAG — Enterprise Knowledge Base",
  description: "Hybrid .NET 10 + pgvector + Microsoft.Extensions.AI RAG Assistant",
};

export default function RootLayout({
  children,
}: Readonly<{
  children: React.ReactNode;
}>) {
  return (
    <html lang="en">
      <head>
        <meta name="color-scheme" content="dark light" />
      </head>
      <body className="bg-background text-foreground antialiased selection:bg-indigo-500/30">
        <UploadLifecycleGuard />
        {children}
      </body>
    </html>
  );
}
