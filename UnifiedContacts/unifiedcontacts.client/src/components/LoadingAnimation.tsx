import { Lottie } from "lottie-react";
import LoadingAnimationJson from "../assets/animations/UC-loader.json";

export function LoadingAnimation() {
  // lottie-react v3: autoplay and loop default to false and have to be set.
  return (
    <Lottie
      src={LoadingAnimationJson}
      autoplay
      loop
      style={{ height: "inherit" }}
    />
  );
}
